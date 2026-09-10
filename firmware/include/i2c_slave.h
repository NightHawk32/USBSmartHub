/**
 * @file    i2c_slave.h
 * @brief   Register file exposed on I2C2 (H1 connector).
 *
 * Mirrors everything the USB HID interface offers, so a board can be driven
 * from a host PC, from another microcontroller, or from both at once.
 * The layout lives in hub_protocol.h.
 */
#ifndef I2C_SLAVE_H
#define I2C_SLAVE_H

#include "stm32f4xx_hal.h"

#ifdef __cplusplus
extern "C" {
#endif

/** Starts listening on the given handle at HUB_I2C_SLAVE_ADDR. */
void i2c_slave_start(I2C_HandleTypeDef *hi2c);

/**
 * Refreshes the readable half of the register file from the core snapshot.
 * Call from the main loop, never from an interrupt.
 */
void i2c_slave_refresh(void);

#ifdef __cplusplus
}
#endif

#endif /* I2C_SLAVE_H */
