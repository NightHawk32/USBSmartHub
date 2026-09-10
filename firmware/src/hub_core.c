/**
 * @file    hub_core.c
 * @brief   Channel state, measurement polling and command dispatch.
 */

#include <string.h>

#include "board.h"
#include "hub_core.h"
#include "ina230.h"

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
static ina230_t           s_ina[HUB_CHANNEL_COUNT];
static channel_state_t    s_ch[HUB_CHANNEL_COUNT];
static hub_status_report_t s_status;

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

void hub_core_init(I2C_HandleTypeDef *ina_i2c)
{
    uint32_t i;

    s_ina_i2c = ina_i2c;

    memset(s_ch, 0, sizeof(s_ch));
    memset(&s_status, 0, sizeof(s_status));

    s_auto_off          = 0u;
    s_i2c_slave_seen    = 0u;
    s_i2c_bus_error     = 0u;
    s_identify_until_ms = 0u;
    s_next_ina_retry_ms = 0u;
    s_poll_index        = 0u;

    s_status.channel_count = HUB_CHANNEL_COUNT;

    /* All outputs start off; the 100k pulldowns already guarantee that. */
    for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
        channel_apply(i);
    }

    for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
        (void)ina230_init(&s_ina[i], s_ina_i2c, g_board_channels[i].ina_addr,
                          BOARD_INA_CALIBRATION);
    }
}

/* ------------------------------------------------------------------------ */
/* Polling                                                                   */
/* ------------------------------------------------------------------------ */

static void poll_faults(uint32_t now)
{
    uint32_t i;

    for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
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

    s_poll_index = (idx + 1u) % HUB_CHANNEL_COUNT;

    if (!dev->online) {
        /* Re-probe occasionally so a board can recover from a bus glitch. */
        if ((int32_t)(now - s_next_ina_retry_ms) < 0) {
            return;
        }
        s_next_ina_retry_ms = now + INA_RETRY_INTERVAL_MS;

        if (ina230_init(dev, s_ina_i2c, g_board_channels[idx].ina_addr,
                        BOARD_INA_CALIBRATION) != HAL_OK) {
            meas->bus_mv = 0u;
            meas->current_100ua = 0;
            meas->power_mw = 0u;
            return;
        }
        s_i2c_bus_error = 0u;
    }

    st = ina230_read_bus_mv(dev, &bus_mv);
    if (st == HAL_OK) {
        st = ina230_read_current_100ua(dev, &current);
    }
    if (st == HAL_OK) {
        st = ina230_read_power_mw(dev, &power_mw);
    }

    if (st != HAL_OK) {
        dev->online = 0u;
        s_i2c_bus_error = 1u;
        s_next_ina_retry_ms = now + INA_RETRY_INTERVAL_MS;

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

    for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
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

    s_status.enable_mask  = enable_mask;
    s_status.pg_mask      = pg_mask;
    s_status.fault_mask   = fault_mask;
    s_status.online_mask  = online_mask;
    s_status.channel_count = HUB_CHANNEL_COUNT;
    s_status.flags        = flags;
    s_status.uptime_ms    = now;
    s_status.seq++;

    drive_leds(now, (uint8_t)(enable_mask != 0u), (uint8_t)(fault_mask != 0u));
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
        if (arg0 >= HUB_CHANNEL_COUNT) {
            return -1;
        }
        channel_set(arg0, arg1);
        return 0;

    case HUB_CMD_SET_MASK:
        for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
            channel_set(i, (uint8_t)((arg0 >> i) & 1u));
        }
        return 0;

    case HUB_CMD_CLEAR_FAULTS:
        for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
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
        for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
            s_ch[i].enabled = 0u;
            channel_apply(i);
        }
        HAL_NVIC_SystemReset();
        return 0;   /* not reached */

    case HUB_CMD_SET_AUTO_OFF:
        s_auto_off = arg0 ? 1u : 0u;
        for (i = 0u; i < HUB_CHANNEL_COUNT; i++) {
            channel_apply(i);
        }
        return 0;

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
    info->channel_count   = HUB_CHANNEL_COUNT;
    info->hw_rev          = BOARD_HW_REV;
    info->shunt_uohm_x10  = BOARD_SHUNT_UOHM_X10;
    info->current_lsb_na  = BOARD_INA_CURRENT_LSB_NA;

    board_read_uid(info->uid);
}
