/**
 * @file    hub_core.c
 * @brief   Channel state, measurement polling and command dispatch.
 */

#include <string.h>

#include "board.h"
#include "boot_protocol.h"
#include "hub_core.h"
#include "ina230.h"
#include "trace.h"

/** A FAULT input has to stay low this long before it counts as a real fault. */
#define FAULT_DEBOUNCE_MS       20u

/** How long to wait before retrying an INA230 that failed to answer. */
#define INA_RETRY_INTERVAL_MS   1000u

/** Identify blink half period. */
#define IDENTIFY_BLINK_MS       125u

typedef struct {
    uint8_t  enabled;          /**< Commanded state.                        */
    uint8_t  fault_latched;    /**< Sticky, cleared by HUB_CMD_CLEAR_FAULTS.*/
    uint32_t fault_since_ms;   /**< 0 when FAULT is not currently low.      */
} channel_state_t;

static I2C_HandleTypeDef *s_ina_i2c;
static ina230_t           s_ina[BOARD_MAX_CHANNELS];
static channel_state_t    s_ch[BOARD_MAX_CHANNELS];
static hub_status_report_t s_status;

/** Channels detected on this board; see detect_channel_count(). */
static uint8_t s_channel_count;

/** Set when nothing answered and s_channel_count is a fallback, not a finding. */
static uint8_t s_channels_assumed;

static uint8_t  s_auto_off;              /**< Latch a faulting channel off.  */
static uint8_t  s_i2c_slave_seen;
static uint8_t  s_i2c_bus_error;
static uint32_t s_identify_until_ms;
static uint32_t s_next_ina_retry_ms;
static uint32_t s_poll_index;            /**< Round robin over the INA230s.  */

/* ------------------------------------------------------------------------ */
/* Channel helpers                                                           */
/* ------------------------------------------------------------------------ */

static void channel_apply(uint32_t idx)
{
    const board_channel_t *ch = &g_board_channels[idx];
    uint8_t on = s_ch[idx].enabled;

    if (s_auto_off && s_ch[idx].fault_latched) {
        on = 0u;
    }

    HAL_GPIO_WritePin(ch->en_port, ch->en_pin, on ? GPIO_PIN_SET : GPIO_PIN_RESET);
}

static void channel_set(uint32_t idx, uint8_t on)
{
    s_ch[idx].enabled = on ? 1u : 0u;

    /*
     * Turning a channel back on is the natural point to drop a stale fault:
     * the switch has already retried internally by now and the operator is
     * explicitly asking for another attempt.
     */
    if (on) {
        s_ch[idx].fault_latched = 0u;
        s_ch[idx].fault_since_ms = 0u;
    }

    channel_apply(idx);
}

/* ------------------------------------------------------------------------ */
/* Init                                                                      */
/* ------------------------------------------------------------------------ */

/**
 * Works out how many channels this board carries from which INA230s answer.
 *
 * The count is the highest populated index plus one, not the number that
 * answered. A board is populated from channel 1 upwards, so that yields the
 * same answer on a healthy board while keeping the channel numbering stable
 * if one sensor in the middle is dead: port 8 must stay port 8 rather than
 * being renumbered because port 3 stopped responding. The gap still shows up
 * in online_mask.
 *
 * If nothing answers at all the I2C bus is broken rather than the board being
 * empty. The switches work regardless, so fall back to the configured maximum
 * and raise HUB_FLAG_CHANNELS_ASSUMED rather than reporting a hub with no
 * channels that the user cannot operate.
 */
static void detect_channel_count(void)
{
    uint8_t highest = 0u;
    uint8_t found = 0u;
    uint32_t i;

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        if (s_ina[i].online) {
            highest = (uint8_t)(i + 1u);
            found++;
        }
    }

    if (found == 0u) {
        s_channel_count = BOARD_MAX_CHANNELS;
        s_channels_assumed = 1u;
    } else {
        s_channel_count = highest;
        s_channels_assumed = 0u;
    }
}

void hub_core_init(I2C_HandleTypeDef *ina_i2c)
{
    uint32_t i;

    s_ina_i2c = ina_i2c;

    memset(s_ch, 0, sizeof(s_ch));
    memset(s_ina, 0, sizeof(s_ina));
    memset(&s_status, 0, sizeof(s_status));

    s_auto_off          = 0u;
    s_i2c_slave_seen    = 0u;
    s_i2c_bus_error     = 0u;
    s_identify_until_ms = 0u;
    s_next_ina_retry_ms = 0u;
    s_poll_index        = 0u;

    /* All outputs start off; the 100k pulldowns already guarantee that. */
    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        channel_apply(i);
    }

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        (void)ina230_init(&s_ina[i], s_ina_i2c, g_board_channels[i].ina_addr,
                          BOARD_INA_CALIBRATION, g_board_shunt_mohm[i]);
    }

    detect_channel_count();
    s_status.channel_count = s_channel_count;
}

uint8_t hub_core_channel_count(void)
{
    return s_channel_count;
}

uint8_t hub_core_online_mask(void)
{
    uint8_t mask = 0u;
    uint32_t i;

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        if (s_ina[i].online) {
            mask |= (uint8_t)(1u << i);
        }
    }
    return mask;
}

void hub_core_trace_boot(void)
{
    uint32_t i;

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        const board_channel_t *ch = &g_board_channels[i];
        uint8_t fault_high = (HAL_GPIO_ReadPin(ch->pg_port, ch->pg_pin) == GPIO_PIN_SET);
        uint16_t bus_mv = 0u;

        trace_printf("  ch%u  %s  INA230 0x%x  shunt %u mR  %s", i + 1u, ch->refdes,
                     ch->ina_addr, g_board_shunt_mohm[i],
                     s_ina[i].online ? "ok     " : "absent ");
        if (s_ina[i].online && ina230_read_bus_mv(&s_ina[i], &bus_mv) == HAL_OK) {
            trace_printf("  vbus %u mV", bus_mv);
        }
        trace_printf("  FAULT %s\r\n", fault_high ? "high" : "LOW");
    }

    trace_printf("  count %u  online 0x%x%s\r\n", s_channel_count,
                 hub_core_online_mask(),
                 s_channels_assumed ? "  (nothing answered, count ASSUMED)" : "");
}

/* ------------------------------------------------------------------------ */
/* Polling                                                                   */
/* ------------------------------------------------------------------------ */

static void poll_faults(uint32_t now)
{
    uint32_t i;

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        const board_channel_t *ch = &g_board_channels[i];
        uint8_t pg = (HAL_GPIO_ReadPin(ch->pg_port, ch->pg_pin) == GPIO_PIN_SET);

        if (pg) {
            s_ch[i].fault_since_ms = 0u;
            continue;
        }

        /*
         * FAULT is only meaningful while the switch is enabled. A disabled
         * channel legitimately holds the pin low on some TPS25210 revisions,
         * and reporting that as a fault would be noise.
         */
        if (!s_ch[i].enabled) {
            s_ch[i].fault_since_ms = 0u;
            continue;
        }

        if (s_ch[i].fault_since_ms == 0u) {
            s_ch[i].fault_since_ms = now ? now : 1u;
        } else if ((now - s_ch[i].fault_since_ms) >= FAULT_DEBOUNCE_MS) {
            if (!s_ch[i].fault_latched) {
                s_ch[i].fault_latched = 1u;
                channel_apply(i);   /* honours auto off if it is enabled */
            }
        }
    }
}

static void poll_one_ina(uint32_t now)
{
    uint32_t idx = s_poll_index;
    ina230_t *dev = &s_ina[idx];
    hub_channel_meas_t *meas = &s_status.ch[idx];
    uint16_t bus_mv = 0u;
    uint16_t power_mw = 0u;
    int16_t current = 0;
    HAL_StatusTypeDef st;

    s_poll_index = (idx + 1u) % BOARD_MAX_CHANNELS;

    if (!dev->online) {
        /* Re-probe occasionally so a board can recover from a bus glitch. */
        if ((int32_t)(now - s_next_ina_retry_ms) < 0) {
            return;
        }
        s_next_ina_retry_ms = now + INA_RETRY_INTERVAL_MS;

        if (ina230_init(dev, s_ina_i2c, g_board_channels[idx].ina_addr,
                        BOARD_INA_CALIBRATION, g_board_shunt_mohm[idx]) != HAL_OK) {
            meas->bus_mv = 0u;
            meas->current_100ua = 0;
            meas->power_mw = 0u;
            return;
        }

        /* A sensor that has just appeared may extend the board. */
        s_i2c_bus_error = 0u;
        detect_channel_count();
    }

    st = ina230_read_bus_mv(dev, &bus_mv);
    if (st == HAL_OK) {
        st = ina230_read_current_100ua(dev, &current);
    }
    if (st == HAL_OK) {
        /* P = V * I; mV * 100 uA / 10000 = mW. */
        uint32_t mag = (uint32_t)((current < 0) ? -(int32_t)current : current);
        uint32_t mw = ((uint32_t)bus_mv * mag + 5000u) / 10000u;
        power_mw = (mw > 0xFFFFu) ? 0xFFFFu : (uint16_t)mw;
    }

    if (st != HAL_OK) {
        dev->online = 0u;
        s_i2c_bus_error = 1u;
        s_next_ina_retry_ms = now + INA_RETRY_INTERVAL_MS;
        detect_channel_count();

        /*
         * A stuck slave leaves the peripheral in an error state; clearing it
         * here means the next channel in the round robin is not dragged down
         * with it.
         */
        if (__HAL_I2C_GET_FLAG(s_ina_i2c, I2C_FLAG_BUSY) != RESET) {
            HAL_I2C_DeInit(s_ina_i2c);
            (void)HAL_I2C_Init(s_ina_i2c);
        }
        return;
    }

    meas->bus_mv = bus_mv;
    meas->current_100ua = current;
    meas->power_mw = power_mw;
}

static void drive_leds(uint32_t now, uint8_t any_on, uint8_t any_fault)
{
    if (s_identify_until_ms != 0u) {
        if ((int32_t)(now - s_identify_until_ms) >= 0) {
            s_identify_until_ms = 0u;
        } else {
            uint8_t phase = (uint8_t)((now / IDENTIFY_BLINK_MS) & 1u);
            board_led_green(phase);
            board_led_red(!phase);
            return;
        }
    }

    /* Green tracks "at least one output live", red is the fault indicator. */
    board_led_green(any_on);

    if (any_fault) {
        board_led_red((uint8_t)((now / 250u) & 1u));
    } else {
        board_led_red(0u);
    }

}

void hub_core_poll(void)
{
    uint32_t now = HAL_GetTick();
    uint8_t enable_mask = 0u;
    uint8_t pg_mask = 0u;
    uint8_t fault_mask = 0u;
    uint8_t online_mask = 0u;
    uint8_t flags = 0u;
    uint32_t i;

    poll_faults(now);
    poll_one_ina(now);

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        const board_channel_t *ch = &g_board_channels[i];

        if (s_ch[i].enabled && !(s_auto_off && s_ch[i].fault_latched)) {
            enable_mask |= (uint8_t)(1u << i);
        }
        if (HAL_GPIO_ReadPin(ch->pg_port, ch->pg_pin) == GPIO_PIN_SET) {
            pg_mask |= (uint8_t)(1u << i);
        }
        if (s_ch[i].fault_latched) {
            fault_mask |= (uint8_t)(1u << i);
        }
        if (s_ina[i].online) {
            online_mask |= (uint8_t)(1u << i);
        }
    }

    if (s_identify_until_ms != 0u) {
        flags |= HUB_FLAG_IDENTIFY;
    }
    if (s_i2c_slave_seen) {
        flags |= HUB_FLAG_I2C_SLAVE_SEEN;
    }
    if (s_auto_off) {
        flags |= HUB_FLAG_AUTO_OFF;
    }
    if (s_i2c_bus_error) {
        flags |= HUB_FLAG_I2C_BUS_ERROR;
    }
    if (s_channels_assumed) {
        flags |= HUB_FLAG_CHANNELS_ASSUMED;
    }

    s_status.enable_mask  = enable_mask;
    s_status.pg_mask      = pg_mask;
    s_status.fault_mask   = fault_mask;
    s_status.online_mask  = online_mask;
    s_status.channel_count = s_channel_count;
    s_status.flags        = flags;
    s_status.uptime_ms    = now;
    s_status.seq++;

    drive_leds(now, (uint8_t)(enable_mask != 0u), (uint8_t)(fault_mask != 0u));
}

/**
 * The bootloader's descriptor, or NULL when the board has none: a board that
 * was flashed with a monolithic image over SWD before the bootloader existed.
 */
static const boot_bl_info_t *bootloader_info(void)
{
    const boot_bl_info_t *bl =
        (const boot_bl_info_t *)(BOOT_FLASH_BASE + BOOT_BL_INFO_OFFSET);

    return (bl->magic == BOOT_BL_MAGIC) ? bl : NULL;
}

/**
 * Restarts into the bootloader. Every output goes off first, exactly as for a
 * plain reset: the bootloader does not supervise faults, so it must not be
 * left driving loads it cannot see.
 */
static void enter_bootloader(void)
{
    uint32_t i;

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        s_ch[i].enabled = 0u;
        channel_apply(i);
    }

    BOOT_MAILBOX->magic     = BOOT_REQUEST_MAGIC;
    BOOT_MAILBOX->magic_inv = ~BOOT_REQUEST_MAGIC;
    BOOT_MAILBOX->reason    = BOOT_REASON_REQUESTED;
    __DSB();

    HAL_NVIC_SystemReset();
}

/* ------------------------------------------------------------------------ */
/* Commands                                                                  */
/* ------------------------------------------------------------------------ */

int hub_core_execute(uint8_t cmd, uint8_t arg0, uint8_t arg1, hub_cmd_source_t src)
{
    uint32_t i;

    if (src == HUB_SRC_I2C) {
        s_i2c_slave_seen = 1u;
    }

    switch (cmd) {
    case HUB_CMD_NOP:
        return 0;

    case HUB_CMD_SET_CHANNEL:
        if (arg0 >= s_channel_count) {
            return -1;
        }
        channel_set(arg0, arg1);
        return 0;

    case HUB_CMD_SET_MASK:
        for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
            channel_set(i, (uint8_t)((arg0 >> i) & 1u));
        }
        return 0;

    case HUB_CMD_CLEAR_FAULTS:
        for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
            if ((arg0 >> i) & 1u) {
                s_ch[i].fault_latched = 0u;
                s_ch[i].fault_since_ms = 0u;
                channel_apply(i);
            }
        }
        return 0;

    case HUB_CMD_IDENTIFY: {
        uint32_t seconds = (arg0 == 0u) ? 3u : arg0;
        s_identify_until_ms = HAL_GetTick() + (seconds * 1000u);
        if (s_identify_until_ms == 0u) {
            s_identify_until_ms = 1u;   /* never collide with the off value */
        }
        return 0;
    }

    case HUB_CMD_RESET:
        if (arg0 != HUB_CMD_RESET_MAGIC) {
            return -1;
        }
        /* Drop every output before the core goes away. */
        for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
            s_ch[i].enabled = 0u;
            channel_apply(i);
        }
        HAL_NVIC_SystemReset();
        return 0;   /* not reached */

    case HUB_CMD_SET_AUTO_OFF:
        s_auto_off = arg0 ? 1u : 0u;
        for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
            channel_apply(i);
        }
        return 0;

    case HUB_CMD_ENTER_BOOTLOADER:
        /*
         * Refused over I2C, where an update cannot be finished, and refused
         * without a bootloader to go to, where the reset would only leave the
         * board running this same image with every output dropped.
         */
        if (src != HUB_SRC_USB || arg0 != HUB_CMD_BOOTLOADER_MAGIC ||
            bootloader_info() == NULL) {
            return -1;
        }
        enter_bootloader();
        return 0;   /* not reached */

    default:
        return -1;
    }
}

const hub_status_report_t *hub_core_status(void)
{
    return &s_status;
}

uint8_t hub_core_enable_mask(void)
{
    return s_status.enable_mask;
}

void hub_core_fill_info(hub_info_report_t *info)
{
    memset(info, 0, sizeof(*info));

    info->proto_version   = HUB_PROTO_VERSION;
    info->fw_major        = BOARD_FW_MAJOR;
    info->fw_minor        = BOARD_FW_MINOR;
    info->fw_patch        = BOARD_FW_PATCH;
    info->channel_count   = s_channel_count;
    info->max_channels    = BOARD_MAX_CHANNELS;
    info->hw_rev          = BOARD_HW_REV;
    info->shunt_uohm_x10  = BOARD_SHUNT_UOHM_X10;
    info->current_lsb_na  = BOARD_INA_CURRENT_LSB_NA;

    board_read_uid(info->uid);

    {
        const boot_bl_info_t *bl = bootloader_info();
        if (bl != NULL) {
            info->bl_major = bl->bl_major;
            info->bl_minor = bl->bl_minor;
            info->bl_patch = bl->bl_patch;
        }
    }
}
