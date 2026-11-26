/**
 * @file    bl_usb_desc.c
 * @brief   USB device and string descriptors for the bootloader.
 *
 * Mirrors ../../src/usbd_desc.c with the bootloader's own product ID and
 * name. The serial number is derived from the STM32 unique device ID exactly
 * as the application derives it, which is what lets a host follow one board
 * from the application into the bootloader and back.
 */

#include "usbd_core.h"
#include "usbd_conf.h"
#include "hub_protocol.h"
#include "bl.h"

#define USBD_LANGID_STRING          0x0409  /* en-US */
#define USBD_MANUFACTURER_STRING    "usbSmartHub"
#define USBD_PRODUCT_STRING         "USB Smart Hub Bootloader"
#define USBD_CONFIGURATION_STRING   "Bootloader Config"
#define USBD_INTERFACE_STRING       "Bootloader Interface"

static uint8_t *bl_device_desc(USBD_SpeedTypeDef speed, uint16_t *length);
static uint8_t *bl_langid_desc(USBD_SpeedTypeDef speed, uint16_t *length);
static uint8_t *bl_manufacturer_desc(USBD_SpeedTypeDef speed, uint16_t *length);
static uint8_t *bl_product_desc(USBD_SpeedTypeDef speed, uint16_t *length);
static uint8_t *bl_serial_desc(USBD_SpeedTypeDef speed, uint16_t *length);
static uint8_t *bl_config_desc(USBD_SpeedTypeDef speed, uint16_t *length);
static uint8_t *bl_interface_desc(USBD_SpeedTypeDef speed, uint16_t *length);

USBD_DescriptorsTypeDef BL_Desc = {
    bl_device_desc,
    bl_langid_desc,
    bl_manufacturer_desc,
    bl_product_desc,
    bl_serial_desc,
    bl_config_desc,
    bl_interface_desc,
};

/** Device descriptor. Bus powered, 500 mA, one configuration. */
__ALIGN_BEGIN static uint8_t s_device_desc[USB_LEN_DEV_DESC] __ALIGN_END = {
    0x12,                       /* bLength                                  */
    USB_DESC_TYPE_DEVICE,       /* bDescriptorType                          */
    0x00, 0x02,                 /* bcdUSB 2.00                              */
    0x00,                       /* bDeviceClass, defined per interface      */
    0x00,                       /* bDeviceSubClass                          */
    0x00,                       /* bDeviceProtocol                          */
    USB_MAX_EP0_SIZE,           /* bMaxPacketSize0                          */
    LOBYTE(HUB_USB_VID), HIBYTE(HUB_USB_VID),
    LOBYTE(BOOT_USB_PID), HIBYTE(BOOT_USB_PID),
    0x00, 0x01,                 /* bcdDevice 1.00                           */
    USBD_IDX_MFC_STR,           /* iManufacturer                            */
    USBD_IDX_PRODUCT_STR,       /* iProduct                                 */
    USBD_IDX_SERIAL_STR,        /* iSerialNumber                            */
    USBD_MAX_NUM_CONFIGURATION  /* bNumConfigurations                       */
};

__ALIGN_BEGIN static uint8_t s_langid_desc[USB_LEN_LANGID_STR_DESC] __ALIGN_END = {
    USB_LEN_LANGID_STR_DESC,
    USB_DESC_TYPE_STRING,
    LOBYTE(USBD_LANGID_STRING),
    HIBYTE(USBD_LANGID_STRING),
};

__ALIGN_BEGIN static uint8_t s_str_desc[USBD_MAX_STR_DESC_SIZ] __ALIGN_END;

/** "0123456789AB" style ASCII rendering of the 96-bit unique ID. */
static char s_serial[25];

static void serial_from_uid(void)
{
    static const char hex[] = "0123456789ABCDEF";
    const uint8_t *uid = (const uint8_t *)UID_BASE;
    uint32_t i;

    for (i = 0u; i < 12u; i++) {
        s_serial[i * 2u]      = hex[(uid[i] >> 4) & 0x0Fu];
        s_serial[i * 2u + 1u] = hex[uid[i] & 0x0Fu];
    }
    s_serial[24] = '\0';
}

static uint8_t *bl_device_desc(USBD_SpeedTypeDef speed, uint16_t *length)
{
    (void)speed;
    *length = (uint16_t)sizeof(s_device_desc);
    return s_device_desc;
}

static uint8_t *bl_langid_desc(USBD_SpeedTypeDef speed, uint16_t *length)
{
    (void)speed;
    *length = (uint16_t)sizeof(s_langid_desc);
    return s_langid_desc;
}

static uint8_t *bl_manufacturer_desc(USBD_SpeedTypeDef speed, uint16_t *length)
{
    (void)speed;
    USBD_GetString((uint8_t *)USBD_MANUFACTURER_STRING, s_str_desc, length);
    return s_str_desc;
}

static uint8_t *bl_product_desc(USBD_SpeedTypeDef speed, uint16_t *length)
{
    (void)speed;
    USBD_GetString((uint8_t *)USBD_PRODUCT_STRING, s_str_desc, length);
    return s_str_desc;
}

static uint8_t *bl_serial_desc(USBD_SpeedTypeDef speed, uint16_t *length)
{
    (void)speed;
    if (s_serial[0] == '\0') {
        serial_from_uid();
    }
    USBD_GetString((uint8_t *)s_serial, s_str_desc, length);
    return s_str_desc;
}

static uint8_t *bl_config_desc(USBD_SpeedTypeDef speed, uint16_t *length)
{
    (void)speed;
    USBD_GetString((uint8_t *)USBD_CONFIGURATION_STRING, s_str_desc, length);
    return s_str_desc;
}

static uint8_t *bl_interface_desc(USBD_SpeedTypeDef speed, uint16_t *length)
{
    (void)speed;
    USBD_GetString((uint8_t *)USBD_INTERFACE_STRING, s_str_desc, length);
    return s_str_desc;
}
