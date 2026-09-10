/**
 * @file    i2c_slave.c
 * @brief   Register file exposed on I2C2 (H1 connector).
 *
 * Protocol: the master writes one register pointer byte, then either keeps
 * writing data bytes or issues a repeated start and reads. The pointer
 * auto-increments after every data byte and wraps at HUB_REG_MAP_SIZE, so a
 * master can pull the whole map in one burst.
 *
 * Writes are only accepted at the four writable registers; everything else is
 * silently ignored so a mis-addressed burst cannot corrupt the map.
 */

#include <string.h>

#include "board.h"
#include "hub_core.h"
#include "i2c_slave.h"

static I2C_HandleTypeDef *s_hi2c;

/** Shadow of the readable map, refreshed from the main loop. */
static uint8_t s_regs[HUB_REG_MAP_SIZE];

static volatile uint8_t s_ptr;          /**< Auto-incrementing register pointer */
static volatile uint8_t s_expect_ptr;   /**< Next received byte is the pointer  */
static volatile uint8_t s_busy;         /**< A transaction is in flight         */
static uint8_t s_rx;
static uint8_t s_tx;

/** Staging for the three byte command block at 0x12..0x14. */
static uint8_t s_pending_cmd;
static uint8_t s_pending_arg0;

static uint8_t reg_read(uint8_t addr)
{
    return (addr < HUB_REG_MAP_SIZE) ? s_regs[addr] : 0xFFu;
}

static void reg_write(uint8_t addr, uint8_t value)
{
    switch (addr) {
    case HUB_REG_ENABLE_MASK:
        (void)hub_core_execute(HUB_CMD_SET_MASK, value, 0u, HUB_SRC_I2C);
        break;

    case HUB_REG_CMD:
        s_pending_cmd = value;
        break;

    case HUB_REG_CMD_ARG0:
        s_pending_arg0 = value;
        break;

    case HUB_REG_CMD_ARG1:
        /* Writing arg1 is what fires the command, so a master always sends
         * the full three byte block. */
        (void)hub_core_execute(s_pending_cmd, s_pending_arg0, value, HUB_SRC_I2C);
        break;

    default:
        /* Read-only or unmapped. */
        break;
    }
}

static void advance(void)
{
    uint8_t next = (uint8_t)(s_ptr + 1u);
    s_ptr = (next >= HUB_REG_MAP_SIZE) ? 0u : next;
}

void i2c_slave_start(I2C_HandleTypeDef *hi2c)
{
    s_hi2c = hi2c;
    s_ptr = 0u;
    s_expect_ptr = 1u;
    s_busy = 0u;
    s_pending_cmd = HUB_CMD_NOP;
    s_pending_arg0 = 0u;

    memset(s_regs, 0, sizeof(s_regs));
    s_regs[HUB_REG_MAGIC0] = HUB_REG_MAGIC0_VALUE;
    s_regs[HUB_REG_MAGIC1] = HUB_REG_MAGIC1_VALUE;

    i2c_slave_refresh();

    (void)HAL_I2C_EnableListen_IT(hi2c);
}

void i2c_slave_refresh(void)
{
    const hub_status_report_t *st = hub_core_status();
    uint32_t i;

    /*
     * Skip the update while a transfer is in flight rather than locking, so a
     * master reading a burst always sees one consistent snapshot.
     */
    if (s_busy) {
        return;
    }

    s_regs[HUB_REG_MAGIC0]        = HUB_REG_MAGIC0_VALUE;
    s_regs[HUB_REG_MAGIC1]        = HUB_REG_MAGIC1_VALUE;
    s_regs[HUB_REG_PROTO_VERSION] = HUB_PROTO_VERSION;
    s_regs[HUB_REG_FW_MAJOR]      = BOARD_FW_MAJOR;
    s_regs[HUB_REG_FW_MINOR]      = BOARD_FW_MINOR;
    s_regs[HUB_REG_FW_PATCH]      = BOARD_FW_PATCH;
    s_regs[HUB_REG_CHANNEL_COUNT] = st->channel_count;
    s_regs[HUB_REG_MAX_CHANNELS]  = BOARD_MAX_CHANNELS;
    s_regs[HUB_REG_HW_REV]        = BOARD_HW_REV;

    s_regs[HUB_REG_ENABLE_MASK]   = st->enable_mask;
    s_regs[HUB_REG_PG_MASK]       = st->pg_mask;
    s_regs[HUB_REG_FAULT_MASK]    = st->fault_mask;
    s_regs[HUB_REG_ONLINE_MASK]   = st->online_mask;
    s_regs[HUB_REG_FLAGS]         = st->flags;
    s_regs[HUB_REG_SEQ]           = st->seq;

    s_regs[HUB_REG_UPTIME_0 + 0u] = (uint8_t)(st->uptime_ms & 0xFFu);
    s_regs[HUB_REG_UPTIME_0 + 1u] = (uint8_t)((st->uptime_ms >> 8) & 0xFFu);
    s_regs[HUB_REG_UPTIME_0 + 2u] = (uint8_t)((st->uptime_ms >> 16) & 0xFFu);
    s_regs[HUB_REG_UPTIME_0 + 3u] = (uint8_t)((st->uptime_ms >> 24) & 0xFFu);

    for (i = 0u; i < HUB_MAX_CHANNELS; i++) {
        uint8_t *p = &s_regs[HUB_REG_CH_BASE + (i * HUB_REG_CH_STRIDE)];
        uint16_t cur = (uint16_t)st->ch[i].current_100ua;

        p[0] = (uint8_t)(st->ch[i].bus_mv & 0xFFu);
        p[1] = (uint8_t)((st->ch[i].bus_mv >> 8) & 0xFFu);
        p[2] = (uint8_t)(cur & 0xFFu);
        p[3] = (uint8_t)((cur >> 8) & 0xFFu);
        p[4] = (uint8_t)(st->ch[i].power_mw & 0xFFu);
        p[5] = (uint8_t)((st->ch[i].power_mw >> 8) & 0xFFu);
    }
}

/* ------------------------------------------------------------------------ */
/* HAL callbacks. I2C1 runs in blocking master mode and never reaches these, */
/* but the instance is checked anyway so the two buses stay independent.     */
/* ------------------------------------------------------------------------ */

void HAL_I2C_AddrCallback(I2C_HandleTypeDef *hi2c, uint8_t TransferDirection,
                          uint16_t AddrMatchCode)
{
    (void)AddrMatchCode;

    if (hi2c->Instance != BOARD_CTRL_I2C) {
        return;
    }

    s_busy = 1u;

    if (TransferDirection == I2C_DIRECTION_TRANSMIT) {
        /* Master writes: the first byte of the frame is the register pointer. */
        s_expect_ptr = 1u;
        (void)HAL_I2C_Slave_Seq_Receive_IT(hi2c, &s_rx, 1u, I2C_NEXT_FRAME);
    } else {
        /* Master reads: serve from the current pointer. */
        s_tx = reg_read(s_ptr);
        advance();
        (void)HAL_I2C_Slave_Seq_Transmit_IT(hi2c, &s_tx, 1u, I2C_NEXT_FRAME);
    }
}

void HAL_I2C_SlaveRxCpltCallback(I2C_HandleTypeDef *hi2c)
{
    if (hi2c->Instance != BOARD_CTRL_I2C) {
        return;
    }

    if (s_expect_ptr) {
        s_ptr = (s_rx < HUB_REG_MAP_SIZE) ? s_rx : 0u;
        s_expect_ptr = 0u;
    } else {
        reg_write(s_ptr, s_rx);
        advance();
    }

    (void)HAL_I2C_Slave_Seq_Receive_IT(hi2c, &s_rx, 1u, I2C_NEXT_FRAME);
}

void HAL_I2C_SlaveTxCpltCallback(I2C_HandleTypeDef *hi2c)
{
    if (hi2c->Instance != BOARD_CTRL_I2C) {
        return;
    }

    s_tx = reg_read(s_ptr);
    advance();
    (void)HAL_I2C_Slave_Seq_Transmit_IT(hi2c, &s_tx, 1u, I2C_NEXT_FRAME);
}

void HAL_I2C_ListenCpltCallback(I2C_HandleTypeDef *hi2c)
{
    if (hi2c->Instance != BOARD_CTRL_I2C) {
        return;
    }

    s_busy = 0u;
    s_expect_ptr = 1u;
    (void)HAL_I2C_EnableListen_IT(hi2c);
}

void HAL_I2C_ErrorCallback(I2C_HandleTypeDef *hi2c)
{
    if (hi2c->Instance != BOARD_CTRL_I2C) {
        return;
    }

    /*
     * A master ending a read NACKs the last byte, which surfaces here as an
     * acknowledge failure. That is the normal end of a transaction, so the
     * only thing to do in every error case is go back to listening.
     */
    __HAL_I2C_CLEAR_FLAG(hi2c, I2C_FLAG_AF);
    s_busy = 0u;
    s_expect_ptr = 1u;
    (void)HAL_I2C_EnableListen_IT(hi2c);
}
