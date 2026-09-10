/**
 * @file    trace.h
 * @brief   Debug console over SWO.
 *
 * Board rev 1 wires the TC2030 header's SWO pin to PB3/TRACESWO, so ITM trace
 * works over the same 4-wire debug cable used for flashing. Earlier revisions
 * routed it to PA15, where nothing could drive it; if you are looking at a
 * board that predates that change, this will stay silent and J-Link RTT is the
 * alternative.
 *
 * The debugger configures the trace pin and the trace clock. This module only
 * checks that it has been done and pushes characters into ITM stimulus port 0,
 * so a board running standalone costs a couple of register reads per call and
 * never blocks waiting for a debugger that is not there.
 */
#ifndef TRACE_H
#define TRACE_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/** Prepares the trace path. Safe to call with no debugger attached. */
void trace_init(void);

/** Writes one character to ITM port 0. Does nothing if trace is not enabled. */
void trace_putc(char c);

/** Writes a NUL terminated string. */
void trace_puts(const char *s);

/**
 * Minimal formatted output: %s, %c, %u, %d, %x and %% only.
 *
 * Deliberately not printf: pulling newlib's formatting in for a debug console
 * would cost more flash than the rest of this firmware.
 */
void trace_printf(const char *fmt, ...);

#ifdef __cplusplus
}
#endif

#endif /* TRACE_H */
