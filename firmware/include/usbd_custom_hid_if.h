/**
 * @file    usbd_custom_hid_if.h
 * @brief   HID interface layer for the USB Smart Hub.
 */
#ifndef USBD_CUSTOM_HID_IF_H
#define USBD_CUSTOM_HID_IF_H

#include "usbd_customhid.h"
#include "hub_protocol.h"

#ifdef __cplusplus
extern "C" {
#endif

extern USBD_CUSTOM_HID_ItfTypeDef HUB_HID_fops;

/**
 * Tells the interface which device instance it serves, so it can re-arm the
 * OUT endpoint after each report. Call once, after registering the interface.
 */
void hub_hid_attach(USBD_HandleTypeDef *pdev);

#ifdef __cplusplus
}
#endif

#endif /* USBD_CUSTOM_HID_IF_H */
