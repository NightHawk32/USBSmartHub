/**
 * @file    usbd_conf.h
 * @brief   Configuration of the ST USB device library for the USB Smart Hub.
 */
#ifndef USBD_CONF_H
#define USBD_CONF_H



#include <string.h>

#include "stm32f4xx_hal.h"
#include "hub_protocol.h"

#ifdef __cplusplus
extern "C" {
#endif

/* ------------------------------------------------------------------------ */
/* Device library configuration                                              */
/* ------------------------------------------------------------------------ */

#define USBD_MAX_NUM_INTERFACES         1U
#define USBD_MAX_NUM_CONFIGURATION      1U
#define USBD_MAX_STR_DESC_SIZ           64U
#define USBD_DEBUG_LEVEL                0U
#define USBD_SELF_POWERED               0U
#define USBD_LPM_ENABLED                0U

/** Device index passed to USBD_Init; this design has a single FS core. */
#define DEVICE_FS                       0U

/* ------------------------------------------------------------------------ */
/* Custom HID class configuration                                            */
/* ------------------------------------------------------------------------ */

/*
 * One 64 byte interrupt endpoint each way. Every report is a report ID byte
 * plus a 63 byte payload, so a report always fits in a single packet and the
 * host never has to reassemble.
 */
#define CUSTOM_HID_EPIN_SIZE            HUB_REPORT_TOTAL_SIZE
#define CUSTOM_HID_EPOUT_SIZE           HUB_REPORT_TOTAL_SIZE
#define USBD_CUSTOMHID_OUTREPORT_BUF_SIZE  HUB_REPORT_TOTAL_SIZE

/* 1 ms polling: the status report is small and operators expect live numbers. */
#define CUSTOM_HID_FS_BINTERVAL         0x01U
#define CUSTOM_HID_HS_BINTERVAL         0x01U

/**
 * Length of the report descriptor in usbd_custom_hid_if.c. The bootloader
 * shares this file but has a descriptor of its own, so its makefile defines
 * the value on the command line instead.
 */
#ifndef USBD_CUSTOM_HID_REPORT_DESC_SIZE
#define USBD_CUSTOM_HID_REPORT_DESC_SIZE  35U
#endif

/*
 * Hand the whole OUT buffer to the interface layer instead of the two byte
 * (index, state) form, and let the interface answer GET_REPORT so the feature
 * report describing the board can be served from the control pipe.
 */
#define USBD_CUSTOMHID_REPORT_BUFFER_EVENT_ENABLED    1U
#define USBD_CUSTOMHID_CTRL_REQ_GET_REPORT_ENABLED    1U

/* ------------------------------------------------------------------------ */
/* Memory management. The device library allocates nothing dynamically here.  */
/* ------------------------------------------------------------------------ */

#define USBD_malloc         USBD_static_malloc
#define USBD_free           USBD_static_free
#define USBD_memset         memset
#define USBD_memcpy         memcpy
#define USBD_Delay          HAL_Delay

void *USBD_static_malloc(uint32_t size);
void  USBD_static_free(void *p);

/* ------------------------------------------------------------------------ */
/* Trace                                                                     */
/* ------------------------------------------------------------------------ */

#define USBD_UsrLog(...)
#define USBD_ErrLog(...)
#define USBD_DbgLog(...)

#ifdef __cplusplus
}
#endif

#endif /* USBD_CONF_H */
