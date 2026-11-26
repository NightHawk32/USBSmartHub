/**
 * @file    ina230.h
 * @brief   Minimal INA230 driver for the eight channel current monitors.
 *
 * The parts sit on I2C1 together with nothing else, so the driver talks to
 * them with blocking transfers from the main loop rather than an interrupt
 * driven state machine.
 */
#ifndef INA230_H
#define INA230_H

#include <stdint.h>
#include "stm32f4xx_hal.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Register map. */
#define INA230_REG_CONFIG       0x00u
#define INA230_REG_SHUNT_V      0x01u
#define INA230_REG_BUS_V        0x02u
#define INA230_REG_POWER        0x03u
#define INA230_REG_CURRENT      0x04u
#define INA230_REG_CALIBRATION  0x05u
#define INA230_REG_MASK_EN      0x06u
#define INA230_REG_ALERT_LIMIT  0x07u
#define INA230_REG_MFG_ID       0xFEu

/** Manufacturer ID the part answers with ("TI"). */
#define INA230_MFG_ID_VALUE     0x5449u

/**
 * CONFIG value used for every channel.
 *
 * Bits 14:12 are reserved and read back as 0b100, so they are written back as
 * found. AVG = 16 samples, bus and shunt conversion times 1.1 ms each, shunt
 * and bus continuous mode. One full conversion therefore takes
 * 16 * (1.1 + 1.1) ms = 35.2 ms, which sets the useful sampling floor for the
 * whole board.
 */
#define INA230_CONFIG_VALUE     0x4527u

/** Measurement scaling, fixed by BOARD_INA_CALIBRATION and the 33 mOhm shunt. */
#define INA230_BUS_LSB_UV       1250u   /**< 1.25 mV per bus voltage count.  */

typedef struct {
    I2C_HandleTypeDef *i2c;
    uint8_t            addr;    /**< 7-bit address. */
    uint8_t            online;  /**< Set once the manufacturer ID matched.  */
    uint16_t           shunt_mohm; /**< Sense resistor, 0 when not fitted.  */
} ina230_t;

/**
 * Probes the part and, if it answers with the expected manufacturer ID,
 * writes CONFIG and CALIBRATION.
 *
 * @return HAL_OK when the device is present and configured.
 */
HAL_StatusTypeDef ina230_init(ina230_t *dev, I2C_HandleTypeDef *i2c,
                              uint8_t addr, uint16_t calibration,
                              uint16_t shunt_mohm);

/** Reads bus voltage in millivolts. */
HAL_StatusTypeDef ina230_read_bus_mv(ina230_t *dev, uint16_t *bus_mv);

/**
 * Reads current in units of 100 uA.
 *
 * Worked out from the shunt voltage register and this channel's own
 * shunt_mohm rather than from the CURRENT register, whose scaling is set by a
 * single CALIBRATION value. That keeps the reading right when channels carry
 * different sense resistors, as they do on a board fitted for testing. A
 * channel with no shunt fitted reads 0.
 */
HAL_StatusTypeDef ina230_read_current_100ua(ina230_t *dev, int16_t *current);

#ifdef __cplusplus
}
#endif

#endif /* INA230_H */
