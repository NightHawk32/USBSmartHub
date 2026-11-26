/**
 * @file    app_header.c
 * @brief   The image header the bootloader checks before starting this image.
 *
 * The linker script places this at BOOT_APP_HEADER_OFFSET, straight after the
 * vector table. image_size and image_crc32 are left zero here and filled in
 * after linking by scripts/fw_seal.py, which is the only point at which the
 * final size and contents are known. An image that skipped that step is
 * refused by the bootloader rather than started.
 */

#include "board.h"
#include "boot_protocol.h"

__attribute__((section(".app_header"), used))
const boot_app_header_t g_app_header = {
    .magic          = BOOT_APP_MAGIC,
    .header_version = BOOT_APP_HEADER_VERSION,
    .header_size    = (uint16_t)sizeof(boot_app_header_t),
    .image_size     = 0u,   /* sealed after linking */
    .image_crc32    = 0u,   /* sealed after linking */
    .fw_major       = BOARD_FW_MAJOR,
    .fw_minor       = BOARD_FW_MINOR,
    .fw_patch       = BOARD_FW_PATCH,
    .hw_rev         = BOARD_HW_REV,
    .proto_version  = HUB_PROTO_VERSION,
    .max_channels   = BOARD_MAX_CHANNELS,
    .reserved       = {0},
};
