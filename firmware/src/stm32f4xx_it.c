/**
 * @file    stm32f4xx_it.c
 * @brief   Cortex-M4 and peripheral interrupt handlers.
 */

#include "main.h"
#include "stm32f4xx_it.h"

/* ------------------------------------------------------------------------ */
/* Cortex-M4 exceptions                                                      */
/* ------------------------------------------------------------------------ */

void NMI_Handler(void)
{
    for (;;) { }
}

void HardFault_Handler(void)
{
    for (;;) { }
}

void MemManage_Handler(void)
{
    for (;;) { }
}

void BusFault_Handler(void)
{
    for (;;) { }
}

void UsageFault_Handler(void)
{
    for (;;) { }
}

void SVC_Handler(void)
{
}

void DebugMon_Handler(void)
{
}

void PendSV_Handler(void)
{
}

void SysTick_Handler(void)
{
    HAL_IncTick();
}

/* ------------------------------------------------------------------------ */
/* Peripherals                                                               */
/* ------------------------------------------------------------------------ */

/** I2C2 is the slave port on H1 and is the only I2C driven by interrupts. */
void I2C2_EV_IRQHandler(void)
{
    HAL_I2C_EV_IRQHandler(&hi2c_ctrl);
}

void I2C2_ER_IRQHandler(void)
{
    HAL_I2C_ER_IRQHandler(&hi2c_ctrl);
}

void OTG_FS_IRQHandler(void)
{
    HAL_PCD_IRQHandler(&hpcd_USB_OTG_FS);
}
