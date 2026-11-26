/**
 * @file    usbd_custom_hid_if.c
 * @brief   HID report descriptor and the glue between the class driver and
 *          the hub core.
 */

#include <string.h>

#include "usbd_custom_hid_if.h"
#include "hub_core.h"

/*
 * Vendor defined report descriptor. Three reports, all 63 payload bytes of
 * opaque data behind a report ID, which is the shape a control application
 * wants and keeps Windows from claiming the device for anything else.
 *
 * The logical range, report size and report count are global items, so they
 * are stated once and inherited by all three reports below.
 */
__ALIGN_BEGIN static uint8_t s_report_desc[] __ALIGN_END = {
    0x06, LOBYTE(HUB_HID_USAGE_PAGE), HIBYTE(HUB_HID_USAGE_PAGE), /* USAGE_PAGE (vendor) */
    0x09, HUB_HID_USAGE,                    /* USAGE                          */
    0xA1, 0x01,                             /* COLLECTION (Application)       */

    0x15, 0x00,                             /*   LOGICAL_MINIMUM (0)          */
    0x26, 0xFF, 0x00,                       /*   LOGICAL_MAXIMUM (255)        */
    0x75, 0x08,                             /*   REPORT_SIZE (8)              */
    0x95, HUB_REPORT_PAYLOAD_SIZE,          /*   REPORT_COUNT (63)            */

    0x85, HUB_REPORT_ID_STATUS,             /*   REPORT_ID (1)                */
    0x09, 0x02,                             /*   USAGE (vendor 0x02)          */
    0x81, 0x02,                             /*   INPUT (Data,Var,Abs)         */

    0x85, HUB_REPORT_ID_COMMAND,            /*   REPORT_ID (2)                */
    0x09, 0x03,                             /*   USAGE (vendor 0x03)          */
    0x91, 0x02,                             /*   OUTPUT (Data,Var,Abs)        */

    0x85, HUB_REPORT_ID_INFO,               /*   REPORT_ID (3)                */
    0x09, 0x04,                             /*   USAGE (vendor 0x04)          */
    0xB1, 0x02,                             /*   FEATURE (Data,Var,Abs)       */

    0xC0                                    /* END_COLLECTION                 */
};

/*
 * The class driver takes the descriptor length from a compile time macro that
 * cannot see this array, so pin the two together here.
 */
_Static_assert(sizeof(s_report_desc) == USBD_CUSTOM_HID_REPORT_DESC_SIZE,
               "USBD_CUSTOM_HID_REPORT_DESC_SIZE does not match s_report_desc");

/** Set by hub_hid_attach(), needed to re-arm the OUT endpoint. */
static USBD_HandleTypeDef *s_pdev;

/** Buffer backing GET_REPORT for the feature report. */
__ALIGN_BEGIN static uint8_t s_feature_buf[HUB_REPORT_TOTAL_SIZE] __ALIGN_END;

static int8_t hub_hid_init(void);
static int8_t hub_hid_deinit(void);
static int8_t hub_hid_out_event(uint8_t *report_buffer);
static uint8_t *hub_hid_get_report(uint16_t *length);

USBD_CUSTOM_HID_ItfTypeDef HUB_HID_fops = {
    s_report_desc,
    hub_hid_init,
    hub_hid_deinit,
    hub_hid_out_event,
    hub_hid_get_report,
};

void hub_hid_attach(USBD_HandleTypeDef *pdev)
{
    s_pdev = pdev;
}

static int8_t hub_hid_init(void)
{
    return USBD_OK;
}

static int8_t hub_hid_deinit(void)
{
    return USBD_OK;
}

/**
 * Called for every report that arrives on the interrupt OUT endpoint, and for
 * a SET_REPORT on the control pipe.
 *
 * Only report ID 2 carries commands. Anything else is dropped rather than
 * guessed at, because a command byte and a report ID share the same value
 * space and misreading one as the other would switch the wrong output.
 *
 * From version 2.11 the ST class driver no longer re-arms the OUT endpoint by
 * itself after delivering a report; the interface has to. Without this the
 * board accepted the first command after enumeration and NAKed every later
 * one, so a host write would hang on the second command.
 */
static int8_t hub_hid_out_event(uint8_t *report_buffer)
{
    const hub_command_report_t *cmd;
    int8_t result = USBD_FAIL;

    if (report_buffer[0] == HUB_REPORT_ID_COMMAND) {
        cmd = (const hub_command_report_t *)&report_buffer[1];
        (void)hub_core_execute(cmd->cmd, cmd->arg0, cmd->arg1, HUB_SRC_USB);
        result = USBD_OK;
    }

    if (s_pdev != NULL) {
        (void)USBD_CUSTOM_HID_ReceivePacket(s_pdev);
    }

    return result;
}

/** Serves GET_REPORT for the feature report describing this board. */
static uint8_t *hub_hid_get_report(uint16_t *length)
{
    hub_info_report_t info;

    hub_core_fill_info(&info);

    s_feature_buf[0] = HUB_REPORT_ID_INFO;
    memcpy(&s_feature_buf[1], &info, sizeof(info));

    *length = HUB_REPORT_TOTAL_SIZE;
    return s_feature_buf;
}
