/**
 * @file    bl_hid_if.c
 * @brief   The bootloader's HID interface: report descriptor, and a one slot
 *          hand-over of requests from the USB interrupt to the main loop.
 *
 * Flash is erased and programmed from the main loop, never from the USB
 * interrupt. A request arriving on the OUT endpoint is copied aside and the
 * endpoint is left un-armed, so the host's next request is NAKed by the
 * hardware until this one has been carried out and answered. That is the
 * whole of the flow control: a host cannot overrun the bootloader however
 * fast it writes.
 */

#include <string.h>

#include "bl.h"
#include "hub_protocol.h"

/*
 * Two reports, 63 payload bytes each behind a report ID: requests out,
 * responses in. Usage 0x02 on the vendor page keeps it distinct from the
 * application (usage 0x01) even to a host that ignores the product ID.
 */
__ALIGN_BEGIN static uint8_t s_report_desc[] __ALIGN_END = {
    0x06, LOBYTE(HUB_HID_USAGE_PAGE), HIBYTE(HUB_HID_USAGE_PAGE), /* USAGE_PAGE (vendor) */
    0x09, BOOT_HID_USAGE,                   /* USAGE                          */
    0xA1, 0x01,                             /* COLLECTION (Application)       */

    0x15, 0x00,                             /*   LOGICAL_MINIMUM (0)          */
    0x26, 0xFF, 0x00,                       /*   LOGICAL_MAXIMUM (255)        */
    0x75, 0x08,                             /*   REPORT_SIZE (8)              */
    0x95, HUB_REPORT_PAYLOAD_SIZE,          /*   REPORT_COUNT (63)            */

    0x85, BOOT_REPORT_ID_REQUEST,           /*   REPORT_ID (0x10)             */
    0x09, 0x01,                             /*   USAGE (vendor 0x01)          */
    0x91, 0x02,                             /*   OUTPUT (Data,Var,Abs)        */

    0x85, BOOT_REPORT_ID_RESPONSE,          /*   REPORT_ID (0x11)             */
    0x09, 0x02,                             /*   USAGE (vendor 0x02)          */
    0x81, 0x02,                             /*   INPUT (Data,Var,Abs)         */

    0xC0                                    /* END_COLLECTION                 */
};

_Static_assert(sizeof(s_report_desc) == USBD_CUSTOM_HID_REPORT_DESC_SIZE,
               "USBD_CUSTOM_HID_REPORT_DESC_SIZE does not match s_report_desc");

static USBD_HandleTypeDef *s_pdev;

static boot_request_t    s_request;
static volatile uint8_t  s_request_pending;

__ALIGN_BEGIN static uint8_t s_in_report[HUB_REPORT_TOTAL_SIZE] __ALIGN_END;

static int8_t bl_hid_init(void);
static int8_t bl_hid_deinit(void);
static int8_t bl_hid_out_event(uint8_t *report_buffer);
static uint8_t *bl_hid_get_report(uint16_t *length);

USBD_CUSTOM_HID_ItfTypeDef BL_HID_fops = {
    s_report_desc,
    bl_hid_init,
    bl_hid_deinit,
    bl_hid_out_event,
    bl_hid_get_report,
};

void bl_hid_attach(USBD_HandleTypeDef *pdev)
{
    s_pdev = pdev;
}

static int8_t bl_hid_init(void)
{
    s_request_pending = 0u;
    return USBD_OK;
}

static int8_t bl_hid_deinit(void)
{
    s_request_pending = 0u;
    return USBD_OK;
}

static void rearm(void)
{
    if (s_pdev != NULL) {
        (void)USBD_CUSTOM_HID_ReceivePacket(s_pdev);
    }
}

/** Runs in the USB interrupt. Only copies; the main loop does the work. */
static int8_t bl_hid_out_event(uint8_t *report_buffer)
{
    if (report_buffer[0] != BOOT_REPORT_ID_REQUEST || s_request_pending) {
        /* Not ours: drop it and listen again straight away. */
        rearm();
        return USBD_FAIL;
    }

    memcpy(&s_request, &report_buffer[1], sizeof(s_request));
    s_request_pending = 1u;

    /* Deliberately not re-armed: see the note at the top of the file. */
    return USBD_OK;
}

/** GET_REPORT on the control pipe: there is nothing to say outside a response. */
static uint8_t *bl_hid_get_report(uint16_t *length)
{
    memset(s_in_report, 0, sizeof(s_in_report));
    s_in_report[0] = BOOT_REPORT_ID_RESPONSE;
    *length = HUB_REPORT_TOTAL_SIZE;
    return s_in_report;
}

int bl_hid_configured(void)
{
    return (s_pdev != NULL) && (s_pdev->dev_state == USBD_STATE_CONFIGURED);
}

int bl_hid_busy(void)
{
    USBD_CUSTOM_HID_HandleTypeDef *hhid;

    if (!bl_hid_configured()) {
        return 0;
    }

    hhid = (USBD_CUSTOM_HID_HandleTypeDef *)s_pdev->pClassDataCmsit[s_pdev->classId];
    return (hhid != NULL) && (hhid->state != CUSTOM_HID_IDLE);
}

int bl_hid_take_request(boot_request_t *request)
{
    if (!s_request_pending || !bl_hid_configured() || bl_hid_busy()) {
        return 0;
    }

    memcpy(request, &s_request, sizeof(*request));
    return 1;
}

void bl_hid_respond(const boot_response_t *response)
{
    s_in_report[0] = BOOT_REPORT_ID_RESPONSE;
    memcpy(&s_in_report[1], response, sizeof(*response));

    (void)USBD_CUSTOM_HID_SendReport(s_pdev, s_in_report, HUB_REPORT_TOTAL_SIZE);

    /*
     * Re-arming touches the same endpoint state the USB interrupt does, so it
     * is done with that interrupt held off.
     */
    __disable_irq();
    s_request_pending = 0u;
    rearm();
    __enable_irq();
}
