/**
 * @file    board.c
 * @brief   Clock tree, GPIO map and small board helpers.
 */

#include "board.h"
#include "main.h"

/*
 * Channel table. Pin numbers in the trailing comments are LQFP-64 pins so the
 * entries can be checked against the netlist without a pinout to hand.
 *
 * The INA230 addresses come from the A1 (pin 1) and A0 (pin 2) strapping of
 * each part, which puts channel n at 0x40 + (n - 1); docs/hardware.md carries
 * the full derivation. Rev 1 bring-up confirmed it with a bus scan.
 *
 * EN_CH8 is PC12, not PB3. The board was revised to free PB3 for TRACESWO,
 * which is what makes SWO usable on the TC2030 header, so do not "tidy" this
 * back into the PB3/PB4/PB5 run that channels 7 and 8 otherwise suggest.
 */
const board_channel_t g_board_channels[BOARD_MAX_CHANNELS] = {
    /* ch  EN pin              PG / FAULT pin      INA230  switch    EN / PG pin */
    /* 1 */ { GPIOC, GPIO_PIN_0,  GPIOC, GPIO_PIN_1,  0x40u, "U2"  }, /*  8 /  9 */
    /* 2 */ { GPIOC, GPIO_PIN_2,  GPIOC, GPIO_PIN_3,  0x41u, "U10" }, /* 10 / 11 */
    /* 3 */ { GPIOA, GPIO_PIN_4,  GPIOA, GPIO_PIN_5,  0x42u, "U11" }, /* 20 / 21 */
    /* 4 */ { GPIOA, GPIO_PIN_6,  GPIOA, GPIO_PIN_7,  0x43u, "U14" }, /* 22 / 23 */
    /* 5 */ { GPIOC, GPIO_PIN_4,  GPIOC, GPIO_PIN_5,  0x44u, "U28" }, /* 24 / 25 */
    /* 6 */ { GPIOB, GPIO_PIN_0,  GPIOB, GPIO_PIN_1,  0x45u, "U23" }, /* 26 / 27 */
    /* 7 */ { GPIOB, GPIO_PIN_5,  GPIOB, GPIO_PIN_4,  0x46u, "U22" }, /* 57 / 56 */
    /* 8 */ { GPIOC, GPIO_PIN_12, GPIOD, GPIO_PIN_2,  0x47u, "U19" }, /* 53 / 54 */
};

const uint16_t g_board_shunt_mohm[HUB_MAX_CHANNELS] = { BOARD_SHUNT_MOHM_LIST };

void board_clock_init(void)
{
    RCC_OscInitTypeDef osc = {0};
    RCC_ClkInitTypeDef clk = {0};

    /*
     * 168 MHz off a 3.3 V rail needs scale 1 voltage scaling and the flash
     * accelerator at 5 wait states.
     */
    __HAL_RCC_PWR_CLK_ENABLE();
    __HAL_PWR_VOLTAGESCALING_CONFIG(PWR_REGULATOR_VOLTAGE_SCALE1);

    osc.OscillatorType       = RCC_OSCILLATORTYPE_HSE;
    osc.HSEState             = RCC_HSE_ON;   /* resonator, not a clock input */
    osc.PLL.PLLState         = RCC_PLL_ON;
    osc.PLL.PLLSource        = RCC_PLLSOURCE_HSE;
    osc.PLL.PLLM             = BOARD_PLL_M;
    osc.PLL.PLLN             = BOARD_PLL_N;
    osc.PLL.PLLP             = BOARD_PLL_P;
    osc.PLL.PLLQ             = BOARD_PLL_Q;
    if (HAL_RCC_OscConfig(&osc) != HAL_OK) {
        Error_Handler();
    }

    clk.ClockType      = RCC_CLOCKTYPE_HCLK | RCC_CLOCKTYPE_SYSCLK |
                         RCC_CLOCKTYPE_PCLK1 | RCC_CLOCKTYPE_PCLK2;
    clk.SYSCLKSource   = RCC_SYSCLKSOURCE_PLLCLK;
    clk.AHBCLKDivider  = RCC_SYSCLK_DIV1;   /* 168 MHz */
    clk.APB1CLKDivider = RCC_HCLK_DIV4;     /*  42 MHz */
    clk.APB2CLKDivider = RCC_HCLK_DIV2;     /*  84 MHz */
    if (HAL_RCC_ClockConfig(&clk, FLASH_LATENCY_5) != HAL_OK) {
        Error_Handler();
    }
}

void board_gpio_init(void)
{
    GPIO_InitTypeDef io = {0};
    uint32_t i;

    __HAL_RCC_GPIOA_CLK_ENABLE();
    __HAL_RCC_GPIOB_CLK_ENABLE();
    __HAL_RCC_GPIOC_CLK_ENABLE();
    __HAL_RCC_GPIOD_CLK_ENABLE();
    __HAL_RCC_GPIOH_CLK_ENABLE();

    /* LEDs off first so a reset never leaves them lit. */
    HAL_GPIO_WritePin(LED_GREEN_PORT, LED_GREEN_PIN, GPIO_PIN_RESET);
    HAL_GPIO_WritePin(LED_RED_PORT, LED_RED_PIN, GPIO_PIN_RESET);

    io.Mode  = GPIO_MODE_OUTPUT_PP;
    io.Pull  = GPIO_NOPULL;
    io.Speed = GPIO_SPEED_FREQ_LOW;
    io.Pin   = LED_GREEN_PIN;
    HAL_GPIO_Init(LED_GREEN_PORT, &io);
    io.Pin   = LED_RED_PIN;
    HAL_GPIO_Init(LED_RED_PORT, &io);

    for (i = 0u; i < BOARD_MAX_CHANNELS; i++) {
        const board_channel_t *ch = &g_board_channels[i];

        /* Drive EN low before switching the pin to an output. */
        HAL_GPIO_WritePin(ch->en_port, ch->en_pin, GPIO_PIN_RESET);

        io.Mode  = GPIO_MODE_OUTPUT_PP;
        io.Pull  = GPIO_NOPULL;          /* 100k pulldown fitted on the board */
        io.Speed = GPIO_SPEED_FREQ_LOW;
        io.Pin   = ch->en_pin;
        HAL_GPIO_Init(ch->en_port, &io);

        /*
         * FAULT is open drain with a 47k pullup fitted, which is weak enough
         * that the internal pullup is worth keeping as well.
         */
        io.Mode  = GPIO_MODE_INPUT;
        io.Pull  = GPIO_PULLUP;
        io.Pin   = ch->pg_pin;
        HAL_GPIO_Init(ch->pg_port, &io);
    }
}

void board_led_green(uint8_t on)
{
    HAL_GPIO_WritePin(LED_GREEN_PORT, LED_GREEN_PIN,
                      on ? GPIO_PIN_SET : GPIO_PIN_RESET);
}

void board_led_red(uint8_t on)
{
    HAL_GPIO_WritePin(LED_RED_PORT, LED_RED_PIN,
                      on ? GPIO_PIN_SET : GPIO_PIN_RESET);
}

void board_read_uid(uint8_t uid[12])
{
    const uint32_t *base = (const uint32_t *)UID_BASE;
    uint32_t i;

    for (i = 0u; i < 3u; i++) {
        uint32_t word = base[i];
        uid[i * 4u + 0u] = (uint8_t)(word & 0xFFu);
        uid[i * 4u + 1u] = (uint8_t)((word >> 8) & 0xFFu);
        uid[i * 4u + 2u] = (uint8_t)((word >> 16) & 0xFFu);
        uid[i * 4u + 3u] = (uint8_t)((word >> 24) & 0xFFu);
    }
}
