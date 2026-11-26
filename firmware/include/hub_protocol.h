/**
 * @file    hub_protocol.h
 * @brief   Wire protocol shared by the USB HID interface and the I2C slave
 *          interface of the USB Smart Hub.
 *
 * This header is the single source of truth for the host/device contract.
 * The C# side mirrors it in software/src/UsbSmartHub.Core/Protocol.cs; keep the
 * two in sync and bump HUB_PROTO_VERSION on any incompatible change.
 *
 * All multi-byte fields are little endian.
 */
#ifndef HUB_PROTOCOL_H
#define HUB_PROTOCOL_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* ------------------------------------------------------------------------ */
/* Identity                                                                  */
/* ------------------------------------------------------------------------ */

/** Bumped whenever the report or register layout changes incompatibly. */
#define HUB_PROTO_VERSION       1u

/**
 * Largest number of channels the wire format can carry.
 *
 * This is a property of the protocol, not of any particular board: the status
 * report has room for exactly eight 6-byte measurement blocks. A board may
 * populate fewer, and reports the number it actually found in
 * hub_status_report_t.channel_count.
 */
#define HUB_MAX_CHANNELS        8u

/**
 * USB identity. 0x1209 is the pid.codes community vendor ID; 0x5B01 is a
 * placeholder that must be registered (or replaced with your own VID/PID)
 * before these boards leave the lab.
 */
#define HUB_USB_VID             0x1209u
#define HUB_USB_PID             0x5B01u

/** Vendor defined HID usage page/usage the device enumerates with. */
#define HUB_HID_USAGE_PAGE      0xFF00u
#define HUB_HID_USAGE           0x0001u

/* ------------------------------------------------------------------------ */
/* HID report IDs and sizes                                                  */
/* ------------------------------------------------------------------------ */

#define HUB_REPORT_ID_STATUS    0x01u   /**< IN,      device to host        */
#define HUB_REPORT_ID_COMMAND   0x02u   /**< OUT,     host to device        */
#define HUB_REPORT_ID_INFO      0x03u   /**< FEATURE, both directions       */

/** Payload size of every report, excluding the leading report ID byte. */
#define HUB_REPORT_PAYLOAD_SIZE 63u

/** Full endpoint packet: report ID + payload. */
#define HUB_REPORT_TOTAL_SIZE   (HUB_REPORT_PAYLOAD_SIZE + 1u)

/* ------------------------------------------------------------------------ */
/* Commands (HID report 0x02 byte 0, and I2C register HUB_REG_CMD)           */
/* ------------------------------------------------------------------------ */

typedef enum {
    HUB_CMD_NOP           = 0x00u,
    /** arg0 = channel index 0..7, arg1 = 0 off, non-zero on. */
    HUB_CMD_SET_CHANNEL   = 0x01u,
    /** arg0 = bitmask of channels to drive on, all others go off. */
    HUB_CMD_SET_MASK      = 0x02u,
    /** arg0 = bitmask of channels whose latched fault should be cleared. */
    HUB_CMD_CLEAR_FAULTS  = 0x03u,
    /** arg0 = duration in seconds, blinks both LEDs so a board can be found. */
    HUB_CMD_IDENTIFY      = 0x04u,
    /** arg0 must equal HUB_CMD_RESET_MAGIC, performs a system reset. */
    HUB_CMD_RESET         = 0x05u,
    /** arg0 = 0 report faults only, non-zero also latches the channel off. */
    HUB_CMD_SET_AUTO_OFF  = 0x06u,
    /**
     * arg0 must equal HUB_CMD_BOOTLOADER_MAGIC. Switches every output off and
     * restarts into the bootloader for a firmware update. USB only: the I2C
     * port rejects it, since an update cannot be completed from there.
     */
    HUB_CMD_ENTER_BOOTLOADER = 0x07u
} hub_cmd_t;

#define HUB_CMD_RESET_MAGIC     0xA5u
#define HUB_CMD_BOOTLOADER_MAGIC 0xB7u

/* ------------------------------------------------------------------------ */
/* Status report (HID report 0x01), 63 bytes                                 */
/* ------------------------------------------------------------------------ */

/** Per-channel measurement block, 6 bytes. */
typedef struct __attribute__((packed)) {
    uint16_t bus_mv;        /**< Load side voltage, millivolts.              */
    int16_t  current_100ua; /**< Current in units of 100 uA (0.1 mA).        */
    uint16_t power_mw;      /**< Power, milliwatts.                          */
} hub_channel_meas_t;

/** Bits of hub_status_report_t.flags. */
#define HUB_FLAG_IDENTIFY       (1u << 0) /**< identify blink in progress    */
#define HUB_FLAG_I2C_SLAVE_SEEN (1u << 1) /**< an I2C master has talked to us*/
#define HUB_FLAG_AUTO_OFF       (1u << 2) /**< faults latch the channel off  */
#define HUB_FLAG_I2C_BUS_ERROR  (1u << 3) /**< INA230 bus error seen         */
/**
 * No INA230 answered, so channel_count is the firmware's configured maximum
 * rather than a detected value. The outputs still switch, only the
 * measurements are missing.
 */
#define HUB_FLAG_CHANNELS_ASSUMED (1u << 4)

typedef struct __attribute__((packed)) {
    uint8_t  seq;            /**< Increments once per generated report.      */
    uint8_t  enable_mask;    /**< Channels currently commanded on.           */
    uint8_t  pg_mask;        /**< 1 = TPS25210 reports power good.           */
    uint8_t  fault_mask;     /**< 1 = latched fault, clear with CLEAR_FAULTS.*/
    uint8_t  online_mask;    /**< 1 = INA230 for that channel is responding. */
    uint8_t  channel_count;  /**< Channels detected on this board, 1..8.      */
    uint8_t  flags;          /**< HUB_FLAG_ bits.                            */
    uint8_t  reserved0;
    uint32_t uptime_ms;      /**< Milliseconds since reset.                  */
    uint8_t  reserved1[3];
    /** Always eight blocks; those past channel_count read as zero. */
    hub_channel_meas_t ch[HUB_MAX_CHANNELS];
} hub_status_report_t;

/* ------------------------------------------------------------------------ */
/* Command report (HID report 0x02), 63 bytes                                */
/* ------------------------------------------------------------------------ */

typedef struct __attribute__((packed)) {
    uint8_t cmd;   /**< hub_cmd_t */
    uint8_t arg0;
    uint8_t arg1;
    uint8_t reserved[HUB_REPORT_PAYLOAD_SIZE - 3u];
} hub_command_report_t;

/* ------------------------------------------------------------------------ */
/* Info report (HID feature report 0x03), 63 bytes                           */
/* ------------------------------------------------------------------------ */

typedef struct __attribute__((packed)) {
    uint8_t  proto_version;      /**< HUB_PROTO_VERSION                      */
    uint8_t  fw_major;
    uint8_t  fw_minor;
    uint8_t  fw_patch;
    uint8_t  channel_count;
    uint8_t  hw_rev;             /**< Board revision, 1 for the 2026-09 build*/
    uint16_t shunt_uohm_x10;     /**< Shunt in units of 10 uOhm, 3300 = 33 mR*/
    uint32_t current_lsb_na;     /**< INA230 current LSB in nA, here 100000  */
    uint8_t  uid[12];            /**< STM32 96-bit unique device ID.         */
    uint8_t  max_channels;       /**< Channels this firmware was built for.  */
    /**
     * Version of the bootloader on this board, all zero when there is none,
     * in which case the firmware cannot be updated over USB.
     */
    uint8_t  bl_major;
    uint8_t  bl_minor;
    uint8_t  bl_patch;
    uint8_t  reserved1[HUB_REPORT_PAYLOAD_SIZE - 28u];
} hub_info_report_t;

/* ------------------------------------------------------------------------ */
/* I2C slave interface                                                       */
/* ------------------------------------------------------------------------ */

/**
 * 7-bit address the hub answers to on I2C2 (H1 connector). R7 and R9 pull
 * both lines to 3V3 on the board, so a master needs none of its own.
 *
 * Access model: write one register pointer byte, then either continue writing
 * data bytes or issue a repeated start and read. The pointer auto-increments
 * and wraps at HUB_REG_MAP_SIZE.
 */
#define HUB_I2C_SLAVE_ADDR      0x42u

typedef enum {
    HUB_REG_MAGIC0        = 0x00u, /**< R   0x55                             */
    HUB_REG_MAGIC1        = 0x01u, /**< R   0x48                             */
    HUB_REG_PROTO_VERSION = 0x02u, /**< R                                    */
    HUB_REG_FW_MAJOR      = 0x03u, /**< R                                    */
    HUB_REG_FW_MINOR      = 0x04u, /**< R                                    */
    HUB_REG_FW_PATCH      = 0x05u, /**< R                                    */
    HUB_REG_CHANNEL_COUNT = 0x06u, /**< R                                    */
    HUB_REG_HW_REV        = 0x07u, /**< R                                    */

    HUB_REG_ENABLE_MASK   = 0x08u, /**< R/W writing switches channels        */
    HUB_REG_PG_MASK       = 0x09u, /**< R                                    */
    HUB_REG_FAULT_MASK    = 0x0Au, /**< R                                    */
    HUB_REG_ONLINE_MASK   = 0x0Bu, /**< R                                    */
    HUB_REG_FLAGS         = 0x0Cu, /**< R   HUB_FLAG_ bits                   */
    HUB_REG_SEQ           = 0x0Du, /**< R   mirrors the HID sequence counter */
    HUB_REG_UPTIME_0      = 0x0Eu, /**< R   uptime_ms, 4 bytes little endian */

    HUB_REG_CMD           = 0x12u, /**< W   hub_cmd_t                        */
    HUB_REG_CMD_ARG0      = 0x13u, /**< W                                    */
    HUB_REG_CMD_ARG1      = 0x14u, /**< W   writing this byte executes cmd   */
    HUB_REG_MAX_CHANNELS  = 0x15u, /**< R   channels this firmware supports  */

    /** Channel measurements: 8 blocks of hub_channel_meas_t, 6 bytes each. */
    HUB_REG_CH_BASE       = 0x20u,

    HUB_REG_MAP_SIZE      = 0x50u  /**< 0x20 + 8 * 6                         */
} hub_reg_t;

#define HUB_REG_CH_STRIDE       6u
#define HUB_REG_MAGIC0_VALUE    0x55u
#define HUB_REG_MAGIC1_VALUE    0x48u

/* ------------------------------------------------------------------------ */
/* Layout guards                                                             */
/* ------------------------------------------------------------------------ */

/*
 * Every report has to fill the payload exactly. A struct that grew or shrank
 * would otherwise be caught only as a truncated or overrunning memcpy at the
 * point of use, so it is pinned down here instead.
 */
#ifndef __cplusplus
_Static_assert(sizeof(hub_channel_meas_t) == HUB_REG_CH_STRIDE,
               "hub_channel_meas_t must match the I2C channel stride");
_Static_assert(sizeof(hub_status_report_t) == HUB_REPORT_PAYLOAD_SIZE,
               "hub_status_report_t must fill the report payload exactly");
_Static_assert(sizeof(hub_command_report_t) == HUB_REPORT_PAYLOAD_SIZE,
               "hub_command_report_t must fill the report payload exactly");
_Static_assert(sizeof(hub_info_report_t) == HUB_REPORT_PAYLOAD_SIZE,
               "hub_info_report_t must fill the report payload exactly");
#endif

#ifdef __cplusplus
}
#endif

#endif /* HUB_PROTOCOL_H */
