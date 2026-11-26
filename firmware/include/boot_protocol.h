/**
 * @file    boot_protocol.h
 * @brief   Contract between the bootloader, the application and the host
 *          update tools: flash layout, the image header, the reboot mailbox
 *          and the bootloader's HID protocol.
 *
 * Mirrored in software/src/UsbSmartHub.Core/Bootloader/BootProtocol.cs and
 * python/usbsmarthub/bootloader.py. docs/firmware-update.md explains the
 * reasoning. All multi-byte fields are little endian.
 *
 * Flash layout of the STM32F405RG (sectors 0..3 are 16 KB, 4 is 64 KB, the
 * rest 128 KB):
 *
 *     0x08000000  sectors 0-1   32 KB   bootloader, never written over USB
 *     0x08008000  sectors 2-11 992 KB   application image
 *
 * The application image carries a header at offset 0x200, straight after the
 * vector table. The bootloader only starts an image whose header, vectors and
 * CRC all check out, so an update that is interrupted at any point leaves the
 * board in the bootloader, waiting for another attempt, rather than bricked.
 */
#ifndef BOOT_PROTOCOL_H
#define BOOT_PROTOCOL_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ------------------------------------------------------------------------ */
/* Flash layout                                                              */
/* ------------------------------------------------------------------------ */

#define BOOT_FLASH_BASE         0x08000000u
#define BOOT_BOOTLOADER_SIZE    0x00008000u    /**< sectors 0 and 1         */
#define BOOT_APP_BASE           0x08008000u    /**< sector 2                */
#define BOOT_APP_MAX_SIZE       (0x00100000u - BOOT_BOOTLOADER_SIZE)

/** Where the image header sits, relative to the start of the image. */
#define BOOT_APP_HEADER_OFFSET  0x200u

/** Where the bootloader's own descriptor sits, relative to 0x08000000. */
#define BOOT_BL_INFO_OFFSET     0x200u

/* ------------------------------------------------------------------------ */
/* Image header                                                              */
/* ------------------------------------------------------------------------ */

#define BOOT_APP_MAGIC          0x41485355u    /**< "USHA"                  */
#define BOOT_APP_HEADER_VERSION 1u

/**
 * Describes an application image. The linker places it at
 * BOOT_APP_HEADER_OFFSET; the build fills image_size and image_crc32 after
 * linking (scripts/fw_seal.py), so the figures cover the final binary.
 *
 * image_crc32 is the standard CRC-32 (as zlib computes it) over the first
 * image_size bytes of the image, with the four bytes of image_crc32 itself
 * taken as zero.
 */
typedef struct __attribute__((packed)) {
    uint32_t magic;           /**< BOOT_APP_MAGIC                           */
    uint16_t header_version;  /**< BOOT_APP_HEADER_VERSION                  */
    uint16_t header_size;     /**< sizeof(boot_app_header_t)                */
    uint32_t image_size;      /**< bytes from the start of the image        */
    uint32_t image_crc32;
    uint8_t  fw_major;
    uint8_t  fw_minor;
    uint8_t  fw_patch;
    uint8_t  hw_rev;          /**< board revision the image was built for   */
    uint8_t  proto_version;   /**< HUB_PROTO_VERSION of the image           */
    uint8_t  max_channels;
    uint8_t  reserved[10];
} boot_app_header_t;

/** Byte offset of image_crc32 within the header. */
#define BOOT_APP_HEADER_CRC_FIELD   12u

/* ------------------------------------------------------------------------ */
/* Bootloader descriptor                                                     */
/* ------------------------------------------------------------------------ */

#define BOOT_BL_MAGIC           0x42485355u    /**< "USHB"                  */

/**
 * The bootloader describes itself at BOOT_FLASH_BASE + BOOT_BL_INFO_OFFSET,
 * so the application can report which bootloader the board carries and a
 * host can tell, before trying, whether an update over USB is possible.
 */
typedef struct __attribute__((packed)) {
    uint32_t magic;           /**< BOOT_BL_MAGIC                            */
    uint8_t  bl_major;
    uint8_t  bl_minor;
    uint8_t  bl_patch;
    uint8_t  protocol;        /**< BOOT_PROTOCOL_VERSION                    */
    uint8_t  hw_rev;
    uint8_t  reserved[7];
} boot_bl_info_t;

/* ------------------------------------------------------------------------ */
/* Reboot mailbox                                                            */
/* ------------------------------------------------------------------------ */

/**
 * The top 16 bytes of SRAM are left out of both linker scripts, so neither
 * program's stack or data ever lands there. SRAM survives a system reset, so
 * the application asks for the bootloader by writing this record and
 * resetting. The magic and its complement make a power-on pattern that
 * happens to match vanishingly unlikely.
 */
#define BOOT_MAILBOX_ADDR       0x2001FFF0u
#define BOOT_MAILBOX_SIZE       16u
#define BOOT_REQUEST_MAGIC      0x544F4F42u    /**< "BOOT"                  */

typedef struct {
    volatile uint32_t magic;
    volatile uint32_t magic_inv;
    volatile uint32_t reason;
    volatile uint32_t reserved;
} boot_mailbox_t;

#define BOOT_MAILBOX            ((boot_mailbox_t *)BOOT_MAILBOX_ADDR)

/* ------------------------------------------------------------------------ */
/* Bootloader USB identity                                                   */
/* ------------------------------------------------------------------------ */

/**
 * The bootloader enumerates under its own product ID and usage, so nothing
 * that looks for the application can mistake it for a hub, and vice versa.
 * It reports the same serial number as the application on the same board,
 * which is how a host follows one board across the reboot.
 *
 * Like the application's 0x5B01, 0x5B02 is a placeholder under the pid.codes
 * vendor ID and has to be registered before boards leave the lab.
 */
#define BOOT_USB_PID            0x5B02u
#define BOOT_HID_USAGE          0x0002u        /**< usage page 0xFF00       */

/** Bumped whenever the bootloader's report layout changes incompatibly. */
#define BOOT_PROTOCOL_VERSION   1u

#define BOOT_REPORT_ID_REQUEST  0x10u          /**< OUT, host to device     */
#define BOOT_REPORT_ID_RESPONSE 0x11u          /**< IN, device to host      */

/* ------------------------------------------------------------------------ */
/* Bootloader requests and responses                                         */
/* ------------------------------------------------------------------------ */

/*
 * Every request gets exactly one response, carrying the request's command and
 * sequence number back, so a host can match them up and resend a request
 * whose response was lost. WRITE is idempotent for that reason: writing a
 * chunk that is already in flash succeeds without programming it again.
 *
 * The OUT endpoint is only re-armed once a request has been carried out, so a
 * host that sends faster than flash can be programmed is simply held off by
 * USB flow control rather than overrunning anything.
 */
typedef enum {
    BOOT_CMD_INFO   = 0x01u, /**< describe the bootloader and the image   */
    BOOT_CMD_ERASE  = 0x02u, /**< arg = image size, erases what it covers */
    BOOT_CMD_WRITE  = 0x03u, /**< arg = offset into the image, len, data  */
    BOOT_CMD_VERIFY = 0x04u, /**< checks the image now in flash           */
    BOOT_CMD_BOOT   = 0x05u  /**< starts the image if it checks out       */
} boot_cmd_t;

/** Largest WRITE payload. A multiple of 4, since flash is programmed in words. */
#define BOOT_WRITE_MAX          48u

typedef struct __attribute__((packed)) {
    uint8_t  cmd;            /**< boot_cmd_t                                */
    uint8_t  seq;            /**< echoed in the response                    */
    uint8_t  len;            /**< WRITE: bytes in data, a multiple of 4     */
    uint8_t  reserved0;
    uint32_t arg;            /**< ERASE: image size; WRITE: image offset    */
    uint8_t  data[BOOT_WRITE_MAX];
    uint8_t  reserved1[63u - 8u - BOOT_WRITE_MAX];
} boot_request_t;

typedef enum {
    BOOT_OK            = 0x00u,
    BOOT_ERR_COMMAND   = 0x01u, /**< unknown command                      */
    BOOT_ERR_RANGE     = 0x02u, /**< outside the image area, or unaligned */
    BOOT_ERR_NOT_ERASED= 0x03u, /**< WRITE beyond what ERASE prepared     */
    BOOT_ERR_FLASH     = 0x04u, /**< the flash controller reported failure*/
    BOOT_ERR_READBACK  = 0x05u, /**< flash does not hold what was written */
    BOOT_ERR_IMAGE     = 0x06u  /**< VERIFY or BOOT: the image is unusable*/
} boot_status_t;

/** Why an image was rejected, in the detail byte of VERIFY and BOOT. */
typedef enum {
    BOOT_IMAGE_OK        = 0x00u,
    BOOT_IMAGE_NO_HEADER = 0x01u, /**< magic or header version wrong       */
    BOOT_IMAGE_SIZE      = 0x02u, /**< size missing or out of range        */
    BOOT_IMAGE_VECTORS   = 0x03u, /**< stack or reset vector implausible   */
    BOOT_IMAGE_CRC       = 0x04u, /**< contents do not match the header    */
    BOOT_IMAGE_HW_REV    = 0x05u  /**< built for another board revision    */
} boot_image_check_t;

/** Why the bootloader is running, reported by INFO. */
typedef enum {
    BOOT_REASON_REQUESTED = 0x01u, /**< the application asked for it       */
    BOOT_REASON_NO_IMAGE  = 0x02u, /**< there is no usable image to start  */
    BOOT_REASON_BUTTON    = 0x03u  /**< reserved                           */
} boot_reason_t;

typedef struct __attribute__((packed)) {
    uint8_t  cmd;            /**< command this answers                      */
    uint8_t  seq;            /**< sequence number this answers              */
    uint8_t  status;         /**< boot_status_t                             */
    uint8_t  detail;         /**< boot_image_check_t for VERIFY and BOOT    */
    uint32_t value;          /**< WRITE: offset + len; VERIFY: CRC computed */
    uint8_t  data[55];       /**< INFO: boot_info_payload_t                 */
} boot_response_t;

/** What INFO returns in boot_response_t.data. */
typedef struct __attribute__((packed)) {
    uint8_t  bl_major;
    uint8_t  bl_minor;
    uint8_t  bl_patch;
    uint8_t  protocol;       /**< BOOT_PROTOCOL_VERSION                     */
    uint8_t  hw_rev;
    uint8_t  reason;         /**< boot_reason_t                             */
    uint8_t  image_check;    /**< boot_image_check_t of what is in flash    */
    uint8_t  write_max;      /**< BOOT_WRITE_MAX                            */
    uint32_t app_base;       /**< BOOT_APP_BASE                             */
    uint32_t app_max_size;   /**< BOOT_APP_MAX_SIZE                         */
    uint8_t  app_major;      /**< version of the image in flash, if its     */
    uint8_t  app_minor;      /**< header is readable, otherwise zero        */
    uint8_t  app_patch;
    uint8_t  reserved0;
    uint8_t  uid[12];        /**< STM32 unique device ID                    */
} boot_info_payload_t;

#ifndef __cplusplus
_Static_assert(sizeof(boot_app_header_t) == 32u, "image header must be 32 bytes");
_Static_assert(sizeof(boot_bl_info_t) == 16u, "bootloader descriptor must be 16 bytes");
_Static_assert(sizeof(boot_mailbox_t) == BOOT_MAILBOX_SIZE, "mailbox size");
_Static_assert(sizeof(boot_request_t) == 63u, "request must fill a report payload");
_Static_assert(sizeof(boot_response_t) == 63u, "response must fill a report payload");
_Static_assert(sizeof(boot_info_payload_t) <= 55u, "INFO payload must fit a response");
_Static_assert((BOOT_WRITE_MAX % 4u) == 0u, "flash is programmed in words");
#endif

#ifdef __cplusplus
}
#endif

#endif /* BOOT_PROTOCOL_H */
