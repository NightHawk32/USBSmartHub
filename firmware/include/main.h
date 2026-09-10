/**
 * @file    main.h
 * @brief   Shared declarations for the USB Smart Hub firmware.
 */
#ifndef MAIN_H
#define MAIN_H

#include "stm32f4xx_hal.h"

#ifdef __cplusplus
extern "C" {
#endif

/** Unrecoverable init failure: kill the outputs, blink the red LED forever. */
void Error_Handler(void);

extern I2C_HandleTypeDef hi2c_ina;
extern I2C_HandleTypeDef hi2c_ctrl;
extern PCD_HandleTypeDef hpcd_USB_OTG_FS;

#ifdef __cplusplus
}
#endif

#endif /* MAIN_H */
