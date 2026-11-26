/**
 * @file    bl_main.c
 * @brief   USB Smart Hub bootloader: decides whether to start the
 *          application, and if not, takes a new image over USB HID.
 *
 * At reset there are three cases:
 *
 *  1. The application left a request in the reboot mailbox. Stay, so the host
 *     can send an update.
 *  2. The image in flash checks out: header, vectors, board revision and CRC.
 *     Jump to it straight away, before touching a single peripheral, so the
 *     application starts from a state as close to reset as possible.
 *  3. Anything else. Stay, and wait for an image.
 *
 * The CRC check is what makes an interrupted update safe: ERASE wipes the
 * header with the rest, so until the last chunk is written and the whole
 * image matches its header again, case 2 can never be taken.
 *
 * Every output stays off while the bootloader runs. It does not supervise the
 * load switches, so it has no business driving them.
 */

#include <string.h>

#include "bl.h"
#include "board.h"
#include "main.h"
#include "usbd_core.h"

/** Requested by the application but left untouched: give the board back. */
#define IDLE_TIMEOUT_MS         60000u

/** Lets the BOOT response reach the host before the reset drops the bus. */
#define BOOT_DELAY_MS           50u

__attribute__((section(".bl_info"), used))
const boot_bl_info_t g_bl_info = {
    .magic    = BOOT_BL_MAGIC,
    .bl_major = BL_VERSION_MAJOR,
    .bl_minor = BL_VERSION_MINOR,
    .bl_patch = BL_VERSION_PATCH,
    .protocol = BOOT_PROTOCOL_VERSION,
    .hw_rev   = BOARD_HW_REV,
    .reserved = {0},
};

static USBD_HandleTypeDef s_usbd;

static uint8_t  s_reason;        /**< boot_reason_t                         */
static uint32_t s_erased_size;   /**< image bytes ERASE has prepared        */
static uint8_t  s_activity;      /**< the host has sent a request           */
static uint8_t  s_reset_pending;
static uint32_t s_reset_at_ms;

/* ------------------------------------------------------------------------ */
/* CRC-32, as zlib computes it                                               */
/* ------------------------------------------------------------------------ */

/*
 * Half-byte table: 64 bytes of flash instead of 1 KB, and still fast enough
 * to check a few hundred kilobytes in well under a second at reset clock.
 */
static const uint32_t s_crc_nibble[16] = {
    0x00000000u, 0x1DB71064u, 0x3B6E20C8u, 0x26D930ACu,
    0x76DC4190u, 0x6B6B51F4u, 0x4DB26158u, 0x5005713Cu,
    0xEDB88320u, 0xF00F9344u, 0xD6D6A3E8u, 0xCB61B38Cu,
    0x9B64C2B0u, 0x86D3D2D4u, 0xA00AE278u, 0xBDBDF21Cu,
};

static uint32_t crc32_update(uint32_t crc, const uint8_t *data, uint32_t length)
{
    while (length--) {
        crc ^= *data++;
        crc = (crc >> 4) ^ s_crc_nibble[crc & 0x0Fu];
        crc = (crc >> 4) ^ s_crc_nibble[crc & 0x0Fu];
    }
    return crc;
}

/* ------------------------------------------------------------------------ */
/* Image checking                                                            */
/* ------------------------------------------------------------------------ */

static const boot_app_header_t *app_header(void)
{
    return (const boot_app_header_t *)(BOOT_APP_BASE + BOOT_APP_HEADER_OFFSET);
}

/**
 * Checks the image in flash the same way scripts/fw_seal.py --check and the
 * host tools do. Writes the CRC it computed to crc_out when the check got
 * that far, zero otherwise.
 */
static boot_image_check_t check_image(uint32_t *crc_out)
{
    const boot_app_header_t *h = app_header();
    const uint32_t *vectors = (const uint32_t *)BOOT_APP_BASE;
    const uint8_t *image = (const uint8_t *)BOOT_APP_BASE;
    static const uint8_t zero[4] = {0u, 0u, 0u, 0u};
    uint32_t size;
    uint32_t sp;
    uint32_t reset;
    uint32_t crc;
    uint32_t crc_at = BOOT_APP_HEADER_OFFSET + BOOT_APP_HEADER_CRC_FIELD;

    if (crc_out != NULL) {
        *crc_out = 0u;
    }

    if (h->magic != BOOT_APP_MAGIC ||
        h->header_version != BOOT_APP_HEADER_VERSION ||
        h->header_size != sizeof(boot_app_header_t)) {
        return BOOT_IMAGE_NO_HEADER;
    }

    size = h->image_size;
    if (size < BOOT_APP_HEADER_OFFSET + sizeof(boot_app_header_t) ||
        size > BOOT_APP_MAX_SIZE) {
        return BOOT_IMAGE_SIZE;
    }

    sp = vectors[0];
    reset = vectors[1];
    if (sp <= 0x20000000u || sp > 0x20020000u ||
        (reset & 1u) == 0u ||
        (reset & ~1u) < BOOT_APP_BASE || (reset & ~1u) >= BOOT_APP_BASE + size) {
        return BOOT_IMAGE_VECTORS;
    }

    crc = 0xFFFFFFFFu;
    crc = crc32_update(crc, image, crc_at);
    crc = crc32_update(crc, zero, sizeof(zero));
    crc = crc32_update(crc, image + crc_at + 4u, size - crc_at - 4u);
    crc ^= 0xFFFFFFFFu;

    if (crc_out != NULL) {
        *crc_out = crc;
    }

    if (crc != h->image_crc32) {
        return BOOT_IMAGE_CRC;
    }

    if (h->hw_rev != BOARD_HW_REV) {
        return BOOT_IMAGE_HW_REV;
    }

    return BOOT_IMAGE_OK;
}

/**
 * Hands the core to the application. Called before anything has been set
 * up, or after everything has been torn down by a reset, so there is no
 * peripheral or interrupt to undo first.
 */
static void __attribute__((noreturn)) jump_to_app(void)
{
    const uint32_t *vectors = (const uint32_t *)BOOT_APP_BASE;

    SCB->VTOR = BOOT_APP_BASE;
    __DSB();
    __ISB();

    __asm volatile(
        "msr msp, %0\n"
        "bx  %1\n"
        :
        : "r"(vectors[0]), "r"(vectors[1])
        : "memory");

    for (;;) { }
}

/* ------------------------------------------------------------------------ */
/* Flash                                                                     */
/* ------------------------------------------------------------------------ */

/** Sector holding an address in the application area, 2..11. */
static uint32_t sector_of(uint32_t address)
{
    if (address < 0x08010000u) {
        return 2u + ((address - 0x08008000u) / 0x4000u);    /* 16 KB: 2, 3 */
    }
    if (address < 0x08020000u) {
        return 4u;                                          /* 64 KB       */
    }
    return 5u + ((address - 0x08020000u) / 0x20000u);       /* 128 KB      */
}

/** First address past a sector. */
static uint32_t sector_end(uint32_t sector)
{
    if (sector <= 3u) {
        return 0x08008000u + ((sector - 1u) * 0x4000u);
    }
    if (sector == 4u) {
        return 0x08020000u;
    }
    return 0x08020000u + ((sector - 4u) * 0x20000u);
}

/*
 * The flash controller's data cache can still hold words read before they
 * were programmed. Resetting it makes the readback check below see flash as
 * it is, not as it was.
 */
static void flush_data_cache(void)
{
    __HAL_FLASH_DATA_CACHE_DISABLE();
    __HAL_FLASH_DATA_CACHE_RESET();
    __HAL_FLASH_DATA_CACHE_ENABLE();
}

static boot_status_t do_erase(uint32_t image_size)
{
    FLASH_EraseInitTypeDef erase = {0};
    uint32_t first = 2u;
    uint32_t last;
    uint32_t failed = 0u;

    if (image_size == 0u || image_size > BOOT_APP_MAX_SIZE) {
        return BOOT_ERR_RANGE;
    }

    last = sector_of(BOOT_APP_BASE + image_size - 1u);

    s_erased_size = 0u;

    HAL_FLASH_Unlock();
    __HAL_FLASH_CLEAR_FLAG(FLASH_FLAG_EOP | FLASH_FLAG_OPERR | FLASH_FLAG_WRPERR |
                           FLASH_FLAG_PGAERR | FLASH_FLAG_PGPERR | FLASH_FLAG_PGSERR);

    /* Sector by sector, so the LED shows that something is happening. */
    for (; first <= last; first++) {
        erase.TypeErase    = FLASH_TYPEERASE_SECTORS;
        erase.Sector       = first;
        erase.NbSectors    = 1u;
        erase.VoltageRange = FLASH_VOLTAGE_RANGE_3;   /* 2.7 to 3.6 V */

        if (HAL_FLASHEx_Erase(&erase, &failed) != HAL_OK) {
            return BOOT_ERR_FLASH;
        }
        board_led_green((uint8_t)(first & 1u));
    }

    flush_data_cache();
    s_erased_size = sector_end(last) - BOOT_APP_BASE;
    return BOOT_OK;
}

static boot_status_t do_write(uint32_t offset, const uint8_t *data, uint32_t length)
{
    uint32_t i;

    if (length == 0u || length > BOOT_WRITE_MAX ||
        (offset & 3u) != 0u || (length & 3u) != 0u ||
        offset + length > BOOT_APP_MAX_SIZE) {
        return BOOT_ERR_RANGE;
    }
    if (offset + length > s_erased_size) {
        return BOOT_ERR_NOT_ERASED;
    }

    for (i = 0u; i < length; i += 4u) {
        uint32_t address = BOOT_APP_BASE + offset + i;
        uint32_t want;
        uint32_t have = *(volatile const uint32_t *)address;

        memcpy(&want, &data[i], sizeof(want));

        /*
         * Already there: this is a resend of a chunk whose response the host
         * never saw, so it succeeds without programming anything.
         */
        if (have == want) {
            continue;
        }
        if (have != 0xFFFFFFFFu) {
            return BOOT_ERR_NOT_ERASED;
        }
        if (HAL_FLASH_Program(FLASH_TYPEPROGRAM_WORD, address, want) != HAL_OK) {
            return BOOT_ERR_FLASH;
        }
    }

    flush_data_cache();

    if (memcmp((const void *)(BOOT_APP_BASE + offset), data, length) != 0) {
        return BOOT_ERR_READBACK;
    }

    return BOOT_OK;
}

/* ------------------------------------------------------------------------ */
/* Requests                                                                  */
/* ------------------------------------------------------------------------ */

static void fill_info(boot_info_payload_t *info)
{
    const boot_app_header_t *h = app_header();

    memset(info, 0, sizeof(*info));
    info->bl_major     = BL_VERSION_MAJOR;
    info->bl_minor     = BL_VERSION_MINOR;
    info->bl_patch     = BL_VERSION_PATCH;
    info->protocol     = BOOT_PROTOCOL_VERSION;
    info->hw_rev       = BOARD_HW_REV;
    info->reason       = s_reason;
    info->image_check  = (uint8_t)check_image(NULL);
    info->write_max    = BOOT_WRITE_MAX;
    info->app_base     = BOOT_APP_BASE;
    info->app_max_size = BOOT_APP_MAX_SIZE;

    if (h->magic == BOOT_APP_MAGIC) {
        info->app_major = h->fw_major;
        info->app_minor = h->fw_minor;
        info->app_patch = h->fw_patch;
    }

    board_read_uid(info->uid);
}

static void handle(const boot_request_t *req, boot_response_t *rsp)
{
    memset(rsp, 0, sizeof(*rsp));
    rsp->cmd = req->cmd;
    rsp->seq = req->seq;

    switch (req->cmd) {
    case BOOT_CMD_INFO:
        rsp->status = BOOT_OK;
        fill_info((boot_info_payload_t *)rsp->data);
        break;

    case BOOT_CMD_ERASE:
        rsp->status = (uint8_t)do_erase(req->arg);
        rsp->value  = s_erased_size;
        break;

    case BOOT_CMD_WRITE:
        rsp->status = (uint8_t)do_write(req->arg, req->data, req->len);
        rsp->value  = req->arg + req->len;
        board_led_green((uint8_t)((req->arg >> 10) & 1u));
        break;

    case BOOT_CMD_VERIFY: {
        uint32_t crc;
        boot_image_check_t check = check_image(&crc);
        rsp->value  = crc;
        rsp->detail = (uint8_t)check;
        rsp->status = (check == BOOT_IMAGE_OK) ? BOOT_OK : BOOT_ERR_IMAGE;
        break;
    }

    case BOOT_CMD_BOOT: {
        uint32_t crc;
        boot_image_check_t check = check_image(&crc);
        rsp->value  = crc;
        rsp->detail = (uint8_t)check;
        if (check == BOOT_IMAGE_OK) {
            rsp->status = BOOT_OK;
            HAL_FLASH_Lock();
            s_reset_pending = 1u;
            s_reset_at_ms = HAL_GetTick() + BOOT_DELAY_MS;
        } else {
            rsp->status = BOOT_ERR_IMAGE;
        }
        break;
    }

    default:
        rsp->status = BOOT_ERR_COMMAND;
        break;
    }
}

/* ------------------------------------------------------------------------ */
/* LEDs                                                                      */
/* ------------------------------------------------------------------------ */

/**
 * Green blinks slowly while waiting, and flickers with the data during a
 * transfer (handle() drives it then). Red stays lit while there is no image
 * the bootloader would start, so a board stuck here says why at a glance.
 */
static void drive_leds(uint32_t now)
{
    static uint32_t last_request_ms;

    if (s_activity) {
        last_request_ms = now;
        s_activity = 0u;
    }

    if (last_request_ms == 0u || (now - last_request_ms) > 500u) {
        board_led_green((uint8_t)((now / 500u) & 1u));
    }

    board_led_red((uint8_t)(s_reason == BOOT_REASON_NO_IMAGE && s_erased_size == 0u));
}

/* ------------------------------------------------------------------------ */
/* Entry                                                                     */
/* ------------------------------------------------------------------------ */

static void usb_init(void)
{
    if (USBD_Init(&s_usbd, &BL_Desc, DEVICE_FS) != USBD_OK) {
        Error_Handler();
    }
    if (USBD_RegisterClass(&s_usbd, USBD_CUSTOM_HID_CLASS) != USBD_OK) {
        Error_Handler();
    }
    if (USBD_CUSTOM_HID_RegisterInterface(&s_usbd, &BL_HID_fops) != USBD_OK) {
        Error_Handler();
    }
    bl_hid_attach(&s_usbd);
    if (USBD_Start(&s_usbd) != USBD_OK) {
        Error_Handler();
    }
}

int main(void)
{
    boot_request_t request;
    boot_response_t response;
    uint8_t touched = 0u;

    if (BOOT_MAILBOX->magic == BOOT_REQUEST_MAGIC &&
        BOOT_MAILBOX->magic_inv == ~BOOT_REQUEST_MAGIC) {
        s_reason = BOOT_REASON_REQUESTED;
    } else if (check_image(NULL) == BOOT_IMAGE_OK) {
        jump_to_app();
    } else {
        s_reason = BOOT_REASON_NO_IMAGE;
    }

    /* One request, one stay: the next reset decides afresh. */
    BOOT_MAILBOX->magic = 0u;
    BOOT_MAILBOX->magic_inv = 0u;

    HAL_Init();
    board_clock_init();
    board_gpio_init();      /* every channel EN driven low */

    /*
     * Hold off connecting for a moment, so a host that saw the application
     * drop off the bus has finished tearing it down before a device with a
     * different product ID appears in its place.
     */
    HAL_Delay(100u);
    usb_init();

    for (;;) {
        uint32_t now = HAL_GetTick();

        if (bl_hid_take_request(&request)) {
            s_activity = 1u;
            touched = 1u;
            handle(&request, &response);
            bl_hid_respond(&response);
        }

        if (s_reset_pending && !bl_hid_busy() &&
            (int32_t)(now - s_reset_at_ms) >= 0) {
            HAL_NVIC_SystemReset();
        }

        /*
         * Entered on request and then left alone, by an update tool that
         * crashed or a stray command: rather than sit here with every output
         * off for good, go back to the image, which is still intact because
         * nothing was erased.
         */
        if (s_reason == BOOT_REASON_REQUESTED && !touched && now > IDLE_TIMEOUT_MS) {
            touched = 1u;   /* decide once, the CRC is not free */
            if (check_image(NULL) == BOOT_IMAGE_OK) {
                HAL_NVIC_SystemReset();
            }
        }

        drive_leds(now);
    }
}

void Error_Handler(void)
{
    __disable_irq();

    for (;;) {
        volatile uint32_t d = 1000000u;
        board_led_red(1u);
        while (d--) { }
        d = 1000000u;
        board_led_red(0u);
        while (d--) { }
    }
}
