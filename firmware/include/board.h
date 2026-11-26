/**
 * @file    board.h
 * @brief   Pin and part map for the USB Smart Hub, rev 1 (2026-09-10 netlist).
 *
 * Everything in this file is derived directly from
 * hardware/usbSmartHub_NetList_2026-09-10.net. See docs/hardware.md for the
 * derivation, the INA230 address table and the outstanding review note on
 * LED drive current.
 *
 * MCU:  STM32F405RGT6, LQFP-64, 8 MHz ceramic resonator (CSTCE8M00G55Z).
 * Rail: AP2112K-3.3 LDO off USB_5V_IN.
 */
#ifndef BOARD_H
#define BOARD_H

#include "stm32f4xx_hal.h"
#include "hub_protocol.h"

#ifdef __cplusplus
extern "C" {
#endif

/** Board revision reported over HID and I2C. */
#define BOARD_HW_REV            1u

/**
 * Channels this firmware is built for.
 *
 * Override at build time for a board that is populated with fewer, for example
 * "make firmware CHANNELS=4". The actual number in use is detected at run time
 * by probing the INA230s; this is only the upper bound on that search and the
 * size of the channel table below.
 */
#ifndef BOARD_MAX_CHANNELS
#define BOARD_MAX_CHANNELS      HUB_MAX_CHANNELS
#endif

#if (BOARD_MAX_CHANNELS < 1u) || (BOARD_MAX_CHANNELS > HUB_MAX_CHANNELS)
#error "BOARD_MAX_CHANNELS must be between 1 and HUB_MAX_CHANNELS"
#endif

/** Firmware version reported over HID and I2C. */
#define BOARD_FW_MAJOR          1u
#define BOARD_FW_MINOR          1u
#define BOARD_FW_PATCH          0u

/* ------------------------------------------------------------------------ */
/* Clocks                                                                    */
/* ------------------------------------------------------------------------ */

/** HSE is the 8 MHz CSTCE8M00G55Z resonator (U3, PH0/PH1). */
#define BOARD_HSE_HZ            8000000u

/** PLL: 8 MHz / M 8 * N 336 / P 2 = 168 MHz core, / Q 7 = 48 MHz for USB FS. */
#define BOARD_PLL_M             8u
#define BOARD_PLL_N             336u
#define BOARD_PLL_P             RCC_PLLP_DIV2
#define BOARD_PLL_Q             7u
#define BOARD_SYSCLK_HZ         168000000u

/* ------------------------------------------------------------------------ */
/* Status LEDs                                                               */
/* ------------------------------------------------------------------------ */

/*
 * LED3 green on PC14 (pin 3, net LED1_GN) and LED2 red on PC15 (pin 4, net
 * LED2_RD), both anode to the pin through 220R (R34 / R33) to ground, so the
 * pin sources the current and a high level lights the LED.
 *
 * PC13..PC15 are the low drive backup domain pins; see docs/hardware.md for
 * why 220R is marginal here.
 */
#define LED_GREEN_PORT          GPIOC
#define LED_GREEN_PIN           GPIO_PIN_14
#define LED_RED_PORT            GPIOC
#define LED_RED_PIN             GPIO_PIN_15

/* ------------------------------------------------------------------------ */
/* Channel control pins                                                      */
/* ------------------------------------------------------------------------ */

/*
 * Per channel the TPS25210 exposes EN (push-pull from the MCU, 100k pulldown
 * on the board so channels come up off) and an open drain FAULT output pulled
 * up to 3V3 through 47k. The FAULT pin is low while the switch is in current
 * limit or thermal shutdown, so "power good" means the input reads high.
 */
typedef struct {
    GPIO_TypeDef *en_port;
    uint16_t      en_pin;
    GPIO_TypeDef *pg_port;
    uint16_t      pg_pin;
    uint8_t       ina_addr;   /**< 7-bit INA230 address for this channel. */
    const char   *refdes;     /**< Load switch reference designator.      */
} board_channel_t;

/** Channel table, index 0 maps to the board label 1. */
extern const board_channel_t g_board_channels[BOARD_MAX_CHANNELS];

/* ------------------------------------------------------------------------ */
/* Current sensing                                                           */
/* ------------------------------------------------------------------------ */

/** Sense resistor per channel (U1, U8, U13, U16, U17, U20, U25, U26). */
#define BOARD_SHUNT_MILLIOHM        33u

/**
 * Sense resistor actually fitted on each channel, in milliohms, 0 when none
 * is. Defaults to the design value everywhere; a board fitted differently for
 * testing overrides it at build time, e.g.
 * `make firmware SHUNTS=500,500,500,500,0,0`. Missing trailing entries are 0.
 */
#ifndef BOARD_SHUNT_MOHM_LIST
#define BOARD_SHUNT_MOHM_LIST       33u, 33u, 33u, 33u, 33u, 33u, 33u, 33u
#endif

extern const uint16_t g_board_shunt_mohm[HUB_MAX_CHANNELS];
#define BOARD_SHUNT_UOHM_X10        3300u   /**< 33 mOhm in units of 10 uOhm */

/**
 * INA230 current LSB, chosen as 100 uA. With a 33 mOhm shunt the +-81.92 mV
 * shunt full scale corresponds to +-2.482 A, comfortably inside the +-3.2767 A
 * that a 100 uA LSB can express in an int16.
 *
 * CAL = 0.00512 / (current_LSB * R_shunt) = 0.00512 / (1e-4 * 0.033) = 1551.5
 */
#define BOARD_INA_CURRENT_LSB_NA    100000u
#define BOARD_INA_CALIBRATION       1551u

/* ------------------------------------------------------------------------ */
/* I2C                                                                       */
/* ------------------------------------------------------------------------ */

/* I2C1 master, PB6 = SCL1 / PB7 = SDA1, 4k7 pullups (R10, R11) on board. */
#define BOARD_INA_I2C               I2C1
#define BOARD_INA_I2C_SPEED_HZ      400000u

/*
 * I2C2 slave, PB10 = SCL2 / PB11 = SDA2, routed to H1 (BM04B-GHS).
 * H1: 1 = 5V, 2 = SCL, 3 = SDA, 4 = GND. R7 and R9 pull both lines to 3V3.
 */
#define BOARD_CTRL_I2C              I2C2
#define BOARD_CTRL_I2C_SPEED_HZ     400000u

/* ------------------------------------------------------------------------ */
/* Board helpers                                                             */
/* ------------------------------------------------------------------------ */

void board_clock_init(void);
void board_gpio_init(void);
void board_led_green(uint8_t on);
void board_led_red(uint8_t on);

/** Copies the 96-bit STM32 unique device ID into a 12 byte buffer. */
void board_read_uid(uint8_t uid[12]);

#ifdef __cplusplus
}
#endif

#endif /* BOARD_H */
