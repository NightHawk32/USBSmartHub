/**
 * @file    trace.c
 * @brief   Debug console over SWO, see trace.h.
 */

#include <stdarg.h>

#include "stm32f4xx_hal.h"
#include "trace.h"

/** Give up rather than spin forever if the ITM FIFO never drains. */
#define TRACE_FIFO_TIMEOUT      2000u

void trace_init(void)
{
    /*
     * Let the debug block keep running while the core is halted or the bus
     * clock is gated, so trace does not stop at a breakpoint. Everything else
     * (the trace pin mux, the trace clock prescaler, ITM unlock) is set up by
     * the debug probe when it enables SWO.
     */
    DBGMCU->CR |= DBGMCU_CR_TRACE_IOEN;
}

/** True when a debugger has enabled trace and port 0 is open. */
static int trace_enabled(void)
{
    return ((CoreDebug->DEMCR & CoreDebug_DEMCR_TRCENA_Msk) != 0u) &&
           ((ITM->TCR & ITM_TCR_ITMENA_Msk) != 0u) &&
           ((ITM->TER & 1u) != 0u);
}

void trace_putc(char c)
{
    uint32_t guard = TRACE_FIFO_TIMEOUT;

    if (!trace_enabled()) {
        return;
    }

    /* Wait for the stimulus port to accept a word, but never indefinitely:
     * a probe that disconnects mid-write must not wedge the firmware. */
    while (ITM->PORT[0].u32 == 0u) {
        if (--guard == 0u) {
            return;
        }
    }

    ITM->PORT[0].u8 = (uint8_t)c;
}

void trace_puts(const char *s)
{
    while (*s != '\0') {
        trace_putc(*s++);
    }
}

static void trace_put_unsigned(uint32_t value, uint32_t base)
{
    static const char digits[] = "0123456789abcdef";
    char buf[11];
    uint32_t i = 0u;

    if (value == 0u) {
        trace_putc('0');
        return;
    }

    while (value != 0u && i < sizeof(buf)) {
        buf[i++] = digits[value % base];
        value /= base;
    }

    while (i-- > 0u) {
        trace_putc(buf[i]);
    }
}

void trace_printf(const char *fmt, ...)
{
    va_list args;

    if (!trace_enabled()) {
        return;
    }

    va_start(args, fmt);

    while (*fmt != '\0') {
        if (*fmt != '%') {
            trace_putc(*fmt++);
            continue;
        }

        fmt++;
        switch (*fmt) {
        case 's': {
            const char *s = va_arg(args, const char *);
            trace_puts(s != NULL ? s : "(null)");
            break;
        }
        case 'c':
            trace_putc((char)va_arg(args, int));
            break;
        case 'u':
            trace_put_unsigned(va_arg(args, uint32_t), 10u);
            break;
        case 'd': {
            int32_t v = va_arg(args, int32_t);
            if (v < 0) {
                trace_putc('-');
                trace_put_unsigned((uint32_t)(-v), 10u);
            } else {
                trace_put_unsigned((uint32_t)v, 10u);
            }
            break;
        }
        case 'x':
            trace_put_unsigned(va_arg(args, uint32_t), 16u);
            break;
        case '%':
            trace_putc('%');
            break;
        case '\0':
            va_end(args);
            return;
        default:
            /* Unknown specifier: show it rather than silently dropping it. */
            trace_putc('%');
            trace_putc(*fmt);
            break;
        }
        fmt++;
    }

    va_end(args);
}
