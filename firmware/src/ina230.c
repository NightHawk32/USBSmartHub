/**
 * @file    ina230.c
 * @brief   Minimal INA230 driver, see ina230.h.
 */

#include "ina230.h"

/** Every INA230 transfer is short; a 5 ms cap keeps a dead part off the bus. */
#define INA230_TIMEOUT_MS   5u

static HAL_StatusTypeDef ina230_read_reg(ina230_t *dev, uint8_t reg, uint16_t *value)
{
    uint8_t raw[2];
    HAL_StatusTypeDef st;

    st = HAL_I2C_Mem_Read(dev->i2c, (uint16_t)(dev->addr << 1), reg,
                          I2C_MEMADD_SIZE_8BIT, raw, sizeof(raw),
                          INA230_TIMEOUT_MS);
    if (st != HAL_OK) {
        return st;
    }

    /* The INA230 is big endian on the wire. */
    *value = (uint16_t)((uint16_t)raw[0] << 8) | raw[1];
    return HAL_OK;
}

static HAL_StatusTypeDef ina230_write_reg(ina230_t *dev, uint8_t reg, uint16_t value)
{
    uint8_t raw[2];

    raw[0] = (uint8_t)(value >> 8);
    raw[1] = (uint8_t)(value & 0xFFu);

    return HAL_I2C_Mem_Write(dev->i2c, (uint16_t)(dev->addr << 1), reg,
                             I2C_MEMADD_SIZE_8BIT, raw, sizeof(raw),
                             INA230_TIMEOUT_MS);
}

HAL_StatusTypeDef ina230_init(ina230_t *dev, I2C_HandleTypeDef *i2c,
                              uint8_t addr, uint16_t calibration,
                              uint16_t shunt_mohm)
{
    uint16_t mfg = 0u;
    HAL_StatusTypeDef st;

    dev->i2c        = i2c;
    dev->addr       = addr;
    dev->online     = 0u;
    dev->shunt_mohm = shunt_mohm;

    st = ina230_read_reg(dev, INA230_REG_MFG_ID, &mfg);
    if (st != HAL_OK) {
        return st;
    }
    if (mfg != INA230_MFG_ID_VALUE) {
        return HAL_ERROR;
    }

    st = ina230_write_reg(dev, INA230_REG_CONFIG, INA230_CONFIG_VALUE);
    if (st != HAL_OK) {
        return st;
    }

    st = ina230_write_reg(dev, INA230_REG_CALIBRATION, calibration);
    if (st != HAL_OK) {
        return st;
    }

    dev->online = 1u;
    return HAL_OK;
}

HAL_StatusTypeDef ina230_read_bus_mv(ina230_t *dev, uint16_t *bus_mv)
{
    uint16_t raw = 0u;
    HAL_StatusTypeDef st = ina230_read_reg(dev, INA230_REG_BUS_V, &raw);

    if (st != HAL_OK) {
        return st;
    }

    /* 1.25 mV per count, kept in integer maths as raw * 5 / 4. */
    *bus_mv = (uint16_t)(((uint32_t)raw * 5u) / 4u);
    return HAL_OK;
}

HAL_StatusTypeDef ina230_read_current_100ua(ina230_t *dev, int16_t *current)
{
    uint16_t raw = 0u;
    int32_t  scaled;
    int32_t  r = (int32_t)dev->shunt_mohm;
    HAL_StatusTypeDef st = ina230_read_reg(dev, INA230_REG_SHUNT_V, &raw);

    if (st != HAL_OK) {
        return st;
    }

    if (r == 0) {
        /* No sense resistor: IN- floats and the register means nothing. */
        *current = 0;
        return HAL_OK;
    }

    /*
     * 2.5 uV per count: I = raw * 2.5 uV / (r mOhm), in 100 uA units that is
     * raw * 25 / r. Rounded to nearest, clamped to what an int16 can carry.
     */
    scaled = (int32_t)(int16_t)raw * 25;
    scaled = (scaled >= 0) ? (scaled + r / 2) / r : (scaled - r / 2) / r;
    if (scaled > INT16_MAX) {
        scaled = INT16_MAX;
    } else if (scaled < INT16_MIN) {
        scaled = INT16_MIN;
    }

    *current = (int16_t)scaled;
    return HAL_OK;
}
