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

/** The vector table, defined by the CMSIS startup file. */
extern const uint32_t g_pfnVectors[];

/**
 * Start up progress, kept in RAM where a debugger can read it with the core
 * halted (J-Link: `mem32 &g_bringup`). If the board ends up in Error_Handler,
 * `stage` says which step failed, which SWO alone cannot always tell: a clock
 * that never locked leaves the trace baud rate wrong as well.
 */
typedef enum {
    BRINGUP_RESET = 0,
    BRINGUP_CLOCK,          /**< HSE resonator and PLL.                 */
    BRINGUP_GPIO,
    BRINGUP_I2C_INA,        /**< I2C1 bus recovery and init.            */
    BRINGUP_I2C_CTRL,
    BRINGUP_INA_PROBE,      /**< INA230 detection.                      */
    BRINGUP_USB,
    BRINGUP_RUNNING,
} bringup_stage_t;

typedef struct {
    uint32_t magic;         /**< 0xB0075EED once written this boot.     */
    uint32_t stage;         /**< bringup_stage_t reached.               */
    uint32_t reset_csr;     /**< RCC_CSR as found, reset cause flags.   */
    uint32_t i2c_recovery;  /**< SCL pulses needed to free SDA, 0xFF = stuck. */
    uint32_t i2c_pullups;   /**< I2C1 external pullups seen: bit 0 SCL, bit 1 SDA. */
    uint32_t channel_count;
    uint32_t online_mask;
} bringup_t;

volatile bringup_t g_bringup;

static void bringup_stage(bringup_stage_t stage)
{
    g_bringup.stage = (uint32_t)stage;
}

/**
 * Frees an I2C bus left holding SDA low.
 *
 * A reset in the middle of an INA230 read, which a debugger does all the
 * time, can leave a sensor driving SDA while it waits for clocks that never
 * come. The peripheral then sees a busy bus forever and every sensor reads
 * as absent. Clocking SCL until SDA is released and finishing with a STOP
 * puts every slave back to idle. Returns the number of clocks needed, or
 * 0xFF if SDA never came free.
 */
/**
 * Checks which I2C lines carry a real external pullup. With the internal
 * pulldown (about 40k) enabled, a fitted 4k7 still holds the line high while
 * an open one reads low. Returns bit 0 for SCL, bit 1 for SDA.
 */
static uint32_t i2c_pullup_check(GPIO_TypeDef *port, uint16_t scl, uint16_t sda)
{
    GPIO_InitTypeDef io = {0};
    uint32_t seen = 0u;

    io.Mode  = GPIO_MODE_INPUT;
    io.Pull  = GPIO_PULLDOWN;
    io.Pin   = scl | sda;
    HAL_GPIO_Init(port, &io);
    HAL_Delay(2u);

    if (HAL_GPIO_ReadPin(port, scl) == GPIO_PIN_SET) {
        seen |= 1u;
    }
    if (HAL_GPIO_ReadPin(port, sda) == GPIO_PIN_SET) {
        seen |= 2u;
    }
    return seen;
}

static uint32_t i2c_bus_recover(GPIO_TypeDef *port, uint16_t scl, uint16_t sda)
{
    GPIO_InitTypeDef io = {0};
    uint32_t pulses = 0u;

    __HAL_RCC_GPIOB_CLK_ENABLE();

    HAL_GPIO_WritePin(port, scl | sda, GPIO_PIN_SET);
    io.Mode  = GPIO_MODE_OUTPUT_OD;
    io.Pull  = GPIO_PULLUP;     /* see HAL_I2C_MspInit: R11 may be missing */
    io.Speed = GPIO_SPEED_FREQ_LOW;
    io.Pin   = scl | sda;
    HAL_GPIO_Init(port, &io);
    HAL_Delay(1u);

    while (HAL_GPIO_ReadPin(port, sda) == GPIO_PIN_RESET) {
        if (pulses >= 9u) {
            return 0xFFu;
        }
        HAL_GPIO_WritePin(port, scl, GPIO_PIN_RESET);
        HAL_Delay(1u);
        HAL_GPIO_WritePin(port, scl, GPIO_PIN_SET);
        HAL_Delay(1u);
        pulses++;
    }

    /* STOP: SDA rising while SCL is high. */
    HAL_GPIO_WritePin(port, sda, GPIO_PIN_RESET);
    HAL_Delay(1u);
    HAL_GPIO_WritePin(port, sda, GPIO_PIN_SET);
    HAL_Delay(1u);

    return pulses;
}

static const char *reset_cause(uint32_t csr)
{
    if (csr & RCC_CSR_LPWRRSTF) { return "low power"; }
    if (csr & RCC_CSR_WWDGRSTF) { return "window watchdog"; }
    if (csr & RCC_CSR_IWDGRSTF) { return "watchdog"; }
    if (csr & RCC_CSR_SFTRSTF)  { return "software"; }
    if (csr & RCC_CSR_PORRSTF)  { return "power on"; }
    if (csr & RCC_CSR_BORRSTF)  { return "brown out"; }
    if (csr & RCC_CSR_PINRSTF)  { return "reset pin"; }
    return "unknown";
}

static void i2c_ina_init(void)
{
    /* PB6 = SCL1, PB7 = SDA1. */
    __HAL_RCC_GPIOB_CLK_ENABLE();
    g_bringup.i2c_pullups = i2c_pullup_check(GPIOB, GPIO_PIN_6, GPIO_PIN_7);
    g_bringup.i2c_recovery = i2c_bus_recover(GPIOB, GPIO_PIN_6, GPIO_PIN_7);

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
    hub_hid_attach(&s_usbd);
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

    /*
     * This image is linked to run at BOOT_APP_BASE behind the bootloader.
     * The bootloader points VTOR here before jumping, but saying so again
     * costs nothing and keeps the image correct when a debugger starts it
     * directly at its reset handler.
     */
    SCB->VTOR = (uint32_t)g_pfnVectors;
    __DSB();

    g_bringup.magic = 0xB0075EEDu;
    g_bringup.reset_csr = RCC->CSR;
    RCC->CSR |= RCC_CSR_RMVF;       /* so the next reset reports its own cause */
    bringup_stage(BRINGUP_RESET);

    HAL_Init();
    bringup_stage(BRINGUP_CLOCK);
    board_clock_init();
    bringup_stage(BRINGUP_GPIO);
    board_gpio_init();
    trace_init();

    bringup_stage(BRINGUP_I2C_INA);
    i2c_ina_init();
    bringup_stage(BRINGUP_I2C_CTRL);
    i2c_ctrl_init();

    bringup_stage(BRINGUP_INA_PROBE);
    hub_core_init(&hi2c_ina);
    g_bringup.channel_count = hub_core_channel_count();
    g_bringup.online_mask = hub_core_online_mask();
    i2c_slave_start(&hi2c_ctrl);

    bringup_stage(BRINGUP_USB);
    usb_device_init();
    bringup_stage(BRINGUP_RUNNING);

    trace_printf("\r\nusbSmartHub %u.%u.%u  hw rev %u  %u of %u channels detected\r\n",
                 BOARD_FW_MAJOR, BOARD_FW_MINOR, BOARD_FW_PATCH, BOARD_HW_REV,
                 hub_core_channel_count(), BOARD_MAX_CHANNELS);
    trace_printf("  reset: %s (RCC_CSR 0x%x)\r\n", reset_cause(g_bringup.reset_csr),
                 g_bringup.reset_csr);
    if ((g_bringup.i2c_pullups & 1u) == 0u) {
        trace_printf("  I2C1: NO external pullup on SCL1 (R11), using internal\r\n");
    }
    if ((g_bringup.i2c_pullups & 2u) == 0u) {
        trace_printf("  I2C1: NO external pullup on SDA1 (R10), using internal\r\n");
    }
    if (g_bringup.i2c_recovery == 0xFFu) {
        trace_printf("  I2C1: SDA STUCK LOW, recovery failed\r\n");
    } else if (g_bringup.i2c_recovery != 0u) {
        trace_printf("  I2C1: freed SDA after %u clocks\r\n", g_bringup.i2c_recovery);
    }
    hub_core_trace_boot();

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

        /*
         * PB6 = SCL1 (pin 58), PB7 = SDA1 (pin 59), 4k7 pullups R11 / R10.
         * The internal pullups stay on as well: the first rev 1 board came up
         * with R11 open, which leaves SCL with no pullup at all, so the bus
         * locks BUSY and no INA230 is found. In parallel with a fitted 4k7
         * they change nothing; on their own they carry the bus at 100 kHz.
         */
        io.Pin  = GPIO_PIN_6 | GPIO_PIN_7;
        io.Pull = GPIO_PULLUP;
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
