/**
 * @file    main.c
 * @brief   USB Smart Hub firmware entry point.
 *
 * Eight switched 5 V outputs, each with a TPS25210 load switch and an INA230
 * bus voltage / current / power monitor. The board is controlled either from a
 * host PC over a vendor defined USB HID interface, or from another controller
 * over the I2C slave port on H1. Both paths share hub_core, so neither can see
 * a different view of the hardware.
 */

#include <string.h>

#include "board.h"
#include "hub_core.h"
#include "i2c_slave.h"
#include "main.h"
#include "trace.h"
#include "usbd_core.h"
#include "usbd_custom_hid_if.h"
#include "usbd_customhid.h"
#include "usbd_desc.h"

/** How often a status report is pushed to the host, in milliseconds. */
#define STATUS_REPORT_INTERVAL_MS   20u

I2C_HandleTypeDef hi2c_ina;    /**< I2C1, master, the eight INA230s. */
I2C_HandleTypeDef hi2c_ctrl;   /**< I2C2, slave, the H1 control port. */

static USBD_HandleTypeDef s_usbd;

static void i2c_ina_init(void)
{
    hi2c_ina.Instance             = BOARD_INA_I2C;
    hi2c_ina.Init.ClockSpeed      = BOARD_INA_I2C_SPEED_HZ;
    hi2c_ina.Init.DutyCycle       = I2C_DUTYCYCLE_2;
    hi2c_ina.Init.OwnAddress1     = 0;
    hi2c_ina.Init.AddressingMode  = I2C_ADDRESSINGMODE_7BIT;
    hi2c_ina.Init.DualAddressMode = I2C_DUALADDRESS_DISABLE;
    hi2c_ina.Init.OwnAddress2     = 0;
    hi2c_ina.Init.GeneralCallMode = I2C_GENERALCALL_DISABLE;
    hi2c_ina.Init.NoStretchMode   = I2C_NOSTRETCH_DISABLE;

    if (HAL_I2C_Init(&hi2c_ina) != HAL_OK) {
        Error_Handler();
    }
}

static void i2c_ctrl_init(void)
{
    hi2c_ctrl.Instance             = BOARD_CTRL_I2C;
    hi2c_ctrl.Init.ClockSpeed      = BOARD_CTRL_I2C_SPEED_HZ;
    hi2c_ctrl.Init.DutyCycle       = I2C_DUTYCYCLE_2;
    hi2c_ctrl.Init.OwnAddress1     = (uint32_t)(HUB_I2C_SLAVE_ADDR << 1);
    hi2c_ctrl.Init.AddressingMode  = I2C_ADDRESSINGMODE_7BIT;
    hi2c_ctrl.Init.DualAddressMode = I2C_DUALADDRESS_DISABLE;
    hi2c_ctrl.Init.OwnAddress2     = 0;
    hi2c_ctrl.Init.GeneralCallMode = I2C_GENERALCALL_DISABLE;
    hi2c_ctrl.Init.NoStretchMode   = I2C_NOSTRETCH_DISABLE;

    if (HAL_I2C_Init(&hi2c_ctrl) != HAL_OK) {
        Error_Handler();
    }
}

static void usb_device_init(void)
{
    if (USBD_Init(&s_usbd, &HUB_Desc, DEVICE_FS) != USBD_OK) {
        Error_Handler();
    }
    if (USBD_RegisterClass(&s_usbd, USBD_CUSTOM_HID_CLASS) != USBD_OK) {
        Error_Handler();
    }
    if (USBD_CUSTOM_HID_RegisterInterface(&s_usbd, &HUB_HID_fops) != USBD_OK) {
        Error_Handler();
    }
    if (USBD_Start(&s_usbd) != USBD_OK) {
        Error_Handler();
    }
}

/**
 * Pushes one status report on the interrupt IN endpoint.
 *
 * The class driver rejects a new report while the previous one is still in
 * flight. That is not an error worth reacting to: the next tick simply sends
 * fresher data, which is what a monitoring host wants anyway.
 */
static void send_status_report(void)
{
    static uint8_t report[HUB_REPORT_TOTAL_SIZE];
    const hub_status_report_t *status = hub_core_status();

    if (s_usbd.dev_state != USBD_STATE_CONFIGURED) {
        return;
    }

    report[0] = HUB_REPORT_ID_STATUS;
    (void)memcpy(&report[1], status, sizeof(*status));

    (void)USBD_CUSTOM_HID_SendReport(&s_usbd, report, HUB_REPORT_TOTAL_SIZE);
}

int main(void)
{
    uint32_t next_report_ms = 0u;

    HAL_Init();
    board_clock_init();
    board_gpio_init();
    trace_init();

    i2c_ina_init();
    i2c_ctrl_init();

    hub_core_init(&hi2c_ina);
    i2c_slave_start(&hi2c_ctrl);

    usb_device_init();

    trace_printf("usbSmartHub %u.%u.%u  hw rev %u  %u of %u channels detected\r\n",
                 BOARD_FW_MAJOR, BOARD_FW_MINOR, BOARD_FW_PATCH, BOARD_HW_REV,
                 hub_core_channel_count(), BOARD_MAX_CHANNELS);

    for (;;) {
        uint32_t now = HAL_GetTick();

        hub_core_poll();
        i2c_slave_refresh();

        if ((int32_t)(now - next_report_ms) >= 0) {
            next_report_ms = now + STATUS_REPORT_INTERVAL_MS;
            send_status_report();
        }
    }
}

void Error_Handler(void)
{
    uint32_t i;

    __disable_irq();

    /* Nothing downstream should stay powered if the board cannot run. */
    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        HAL_GPIO_WritePin(g_board_channels[i].en_port,
                          g_board_channels[i].en_pin, GPIO_PIN_RESET);
    }

    board_led_green(0u);

    for (;;) {
        /* Busy blink; the systick interrupt is gone by now. */
        volatile uint32_t d = 1000000u;
        board_led_red(1u);
        while (d--) { }
        d = 1000000u;
        board_led_red(0u);
        while (d--) { }
    }
}

/**
 * HAL peripheral init hook. Kept here rather than in a separate msp file
 * because only the two I2C buses need it; USB does its own in usbd_conf.c.
 */
void HAL_I2C_MspInit(I2C_HandleTypeDef *hi2c)
{
    GPIO_InitTypeDef io = {0};

    io.Mode      = GPIO_MODE_AF_OD;
    io.Speed     = GPIO_SPEED_FREQ_VERY_HIGH;
    io.Alternate = GPIO_AF4_I2C1;

    if (hi2c->Instance == I2C1) {
        __HAL_RCC_GPIOB_CLK_ENABLE();

        /* PB6 = SCL1 (pin 58), PB7 = SDA1 (pin 59), 4k7 pullups fitted. */
        io.Pin  = GPIO_PIN_6 | GPIO_PIN_7;
        io.Pull = GPIO_NOPULL;
        HAL_GPIO_Init(GPIOB, &io);

        __HAL_RCC_I2C1_CLK_ENABLE();
    } else if (hi2c->Instance == I2C2) {
        __HAL_RCC_GPIOB_CLK_ENABLE();

        /*
         * PB10 = SCL2 (pin 29), PB11 = SDA2 (pin 30), routed to H1. There are
         * no pullups on this bus, so the internal ones are enabled to keep the
         * lines defined when no master is attached. They are far too weak for
         * 400 kHz, the external master still has to fit real pullups.
         */
        io.Pin       = GPIO_PIN_10 | GPIO_PIN_11;
        io.Pull      = GPIO_PULLUP;
        io.Alternate = GPIO_AF4_I2C2;
        HAL_GPIO_Init(GPIOB, &io);

        __HAL_RCC_I2C2_CLK_ENABLE();

        HAL_NVIC_SetPriority(I2C2_EV_IRQn, 5, 0);
        HAL_NVIC_EnableIRQ(I2C2_EV_IRQn);
        HAL_NVIC_SetPriority(I2C2_ER_IRQn, 5, 0);
        HAL_NVIC_EnableIRQ(I2C2_ER_IRQn);
    }
}

void HAL_I2C_MspDeInit(I2C_HandleTypeDef *hi2c)
{
    if (hi2c->Instance == I2C1) {
        __HAL_RCC_I2C1_CLK_DISABLE();
        HAL_GPIO_DeInit(GPIOB, GPIO_PIN_6 | GPIO_PIN_7);
    } else if (hi2c->Instance == I2C2) {
        __HAL_RCC_I2C2_CLK_DISABLE();
        HAL_GPIO_DeInit(GPIOB, GPIO_PIN_10 | GPIO_PIN_11);
        HAL_NVIC_DisableIRQ(I2C2_EV_IRQn);
        HAL_NVIC_DisableIRQ(I2C2_ER_IRQn);
    }
}
