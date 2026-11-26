/**
 * @file    hub_core.h
 * @brief   Channel state, measurement polling and command dispatch.
 *
 * This is the one place that owns the hub state. Both transports, USB HID and
 * the I2C slave, are thin shells that call hub_core_execute() and read the
 * cached status snapshot, so the two interfaces can never drift apart.
 */
#ifndef HUB_CORE_H
#define HUB_CORE_H

#include <stdint.h>
#include "hub_protocol.h"
#include "stm32f4xx_hal.h"

#ifdef __cplusplus
extern "C" {
#endif

/** Where a command arrived from, used only for diagnostics and flags. */
typedef enum {
    HUB_SRC_USB = 0,
    HUB_SRC_I2C = 1
} hub_cmd_source_t;

/**
 * Brings up the channel GPIOs and probes the I2C bus to find out how many
 * channels this board is actually populated with.
 */
void hub_core_init(I2C_HandleTypeDef *ina_i2c);

/**
 * Channels detected on this board, 1..BOARD_MAX_CHANNELS.
 *
 * Derived from which INA230s answer on I2C1, so a board built with fewer
 * channels reports fewer without a firmware change.
 */
uint8_t hub_core_channel_count(void);

/**
 * Runs one iteration of the housekeeping loop: samples FAULT inputs, refreshes
 * one INA230 per call, drives the LEDs and rebuilds the status snapshot.
 * Safe to call as fast as the main loop spins.
 */
void hub_core_poll(void);

/**
 * Applies a command. Returns 0 on success, negative when the command or its
 * arguments were rejected.
 */
int hub_core_execute(uint8_t cmd, uint8_t arg0, uint8_t arg1, hub_cmd_source_t src);

/** Latest status snapshot. Never NULL. */
const hub_status_report_t *hub_core_status(void);

/** Fills the feature report describing this board. */
void hub_core_fill_info(hub_info_report_t *info);

/** Current enable mask, exposed for the I2C register map. */
uint8_t hub_core_enable_mask(void);

/** Bit n set when channel n's INA230 answered at start up. */
uint8_t hub_core_online_mask(void);

/**
 * Prints what start up found on every channel slot over SWO: the INA230
 * address and whether it answered, the FAULT pin level and, for a sensor that
 * answered, one bus voltage reading. Meant for board bring up.
 */
void hub_core_trace_boot(void);

#ifdef __cplusplus
}
#endif

#endif /* HUB_CORE_H */
