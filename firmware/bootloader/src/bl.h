/**
 * @file    bl.h
 * @brief   Internal interfaces of the USB Smart Hub bootloader.
 */
#ifndef BL_H
#define BL_H

#include <stdint.h>

#include "boot_protocol.h"
#include "usbd_customhid.h"

/** Bootloader version, reported by INFO and in the descriptor at 0x200. */
#define BL_VERSION_MAJOR    1u
#define BL_VERSION_MINOR    0u
#define BL_VERSION_PATCH    0u

/* bl_usb_desc.c */
extern USBD_DescriptorsTypeDef BL_Desc;

/* bl_hid_if.c */
extern USBD_CUSTOM_HID_ItfTypeDef BL_HID_fops;

/** Binds the interface to its device instance. Call after registering it. */
void bl_hid_attach(USBD_HandleTypeDef *pdev);

/**
 * Takes the pending request, if there is one and the IN endpoint is free to
 * carry its answer. Returns 1 and fills request when it does. The OUT
 * endpoint stays NAKing until bl_hid_respond() is called.
 */
int bl_hid_take_request(boot_request_t *request);

/** Sends the response to the request just taken and re-arms the OUT endpoint. */
void bl_hid_respond(const boot_response_t *response);

/** True once the host has configured the device. */
int bl_hid_configured(void);

/** True while a response is still waiting to be collected by the host. */
int bl_hid_busy(void);

#endif /* BL_H */
