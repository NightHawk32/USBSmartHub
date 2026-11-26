###############################################################################
# USB Smart Hub bootloader - STM32F405RGT6
#
# Normally built from ../Makefile ("make firmware" at the top level). Builds
# build/usbSmartHubBoot.elf, .hex and .bin, linked into the first 32 KB of
# flash. See ../include/boot_protocol.h and docs/firmware-update.md.
#
# The bootloader is always built size optimised: it has a hard 32 KB budget
# and nothing in it is worth stepping through at -Og.
###############################################################################

TARGET := usbSmartHubBoot
BUILD  := build

ROOT_DIR       ?= $(abspath ../..)
TOOLS_DIR      ?= $(ROOT_DIR)/tools
ARM_SDK_DIR    ?= $(firstword $(wildcard $(TOOLS_DIR)/arm-gnu-toolchain-*-arm-none-eabi))
CMSIS_CORE_DIR ?= $(TOOLS_DIR)/cmsis_core
CMSIS_F4_DIR   ?= $(TOOLS_DIR)/cmsis_device_f4
HAL_F4_DIR     ?= $(TOOLS_DIR)/stm32f4xx_hal_driver
USB_DEVICE_DIR ?= $(TOOLS_DIR)/stm32_mw_usb_device

ifeq ($(ARM_SDK_DIR),)
  $(error Arm toolchain not found. Run "make arm_sdk_install" in $(ROOT_DIR))
endif

PREFIX  := $(ARM_SDK_DIR)/bin/arm-none-eabi-
CC      := "$(PREFIX)gcc"
AS      := "$(PREFIX)gcc" -x assembler-with-cpp
OBJCOPY := "$(PREFIX)objcopy"
SIZE    := "$(PREFIX)size"

# ---------------------------------------------------------------------------
# Sources. board.c and usbd_conf.c are shared with the application, so both
# programs agree on the clock tree, the pin map and the USB core setup.
# ---------------------------------------------------------------------------
C_SOURCES := \
  src/bl_main.c \
  src/bl_hid_if.c \
  src/bl_usb_desc.c \
  src/bl_it.c \
  ../src/board.c \
  ../src/usbd_conf.c \
  ../src/syscalls.c \
  $(CMSIS_F4_DIR)/Source/Templates/system_stm32f4xx.c

HAL_SOURCES := \
  stm32f4xx_hal.c \
  stm32f4xx_hal_cortex.c \
  stm32f4xx_hal_flash.c \
  stm32f4xx_hal_flash_ex.c \
  stm32f4xx_hal_gpio.c \
  stm32f4xx_hal_pcd.c \
  stm32f4xx_hal_pcd_ex.c \
  stm32f4xx_hal_pwr.c \
  stm32f4xx_hal_pwr_ex.c \
  stm32f4xx_hal_rcc.c \
  stm32f4xx_hal_rcc_ex.c \
  stm32f4xx_ll_usb.c

C_SOURCES += $(addprefix $(HAL_F4_DIR)/Src/,$(HAL_SOURCES))

C_SOURCES += \
  $(USB_DEVICE_DIR)/Core/Src/usbd_core.c \
  $(USB_DEVICE_DIR)/Core/Src/usbd_ctlreq.c \
  $(USB_DEVICE_DIR)/Core/Src/usbd_ioreq.c \
  $(USB_DEVICE_DIR)/Class/CustomHID/Src/usbd_customhid.c

ASM_SOURCES := $(CMSIS_F4_DIR)/Source/Templates/gcc/startup_stm32f405xx.s

LDSCRIPT := ld/bootloader.ld

# ---------------------------------------------------------------------------
# Flags
# ---------------------------------------------------------------------------
MCU := -mcpu=cortex-m4 -mthumb -mfpu=fpv4-sp-d16 -mfloat-abi=hard

# The bootloader's report descriptor is shorter than the application's; the
# shared usbd_conf.h takes its length from here.
C_DEFS := -DUSE_HAL_DRIVER -DSTM32F405xx -DUSBD_CUSTOM_HID_REPORT_DESC_SIZE=29U

C_INCLUDES := \
  -Isrc \
  -I../include \
  -I$(CMSIS_CORE_DIR)/Include \
  -I$(CMSIS_F4_DIR)/Include \
  -I$(HAL_F4_DIR)/Inc \
  -I$(USB_DEVICE_DIR)/Core/Inc \
  -I$(USB_DEVICE_DIR)/Class/CustomHID/Inc

WARNINGS := -Wall -Wextra -Wshadow -Wdouble-promotion

CFLAGS := $(MCU) $(C_DEFS) $(C_INCLUDES) $(WARNINGS) \
          -std=c11 -ffunction-sections -fdata-sections -Os -g

VENDOR_CFLAGS := $(filter-out $(WARNINGS),$(CFLAGS)) -Wall

ASFLAGS := $(MCU) -Wall -fdata-sections -ffunction-sections

LDFLAGS := $(MCU) -specs=nano.specs -T$(LDSCRIPT) \
           -Wl,-Map=$(BUILD)/$(TARGET).map,--cref -Wl,--gc-sections \
           -Wl,--no-warn-rwx-segments -Wl,--print-memory-usage

# ---------------------------------------------------------------------------
# Objects
# ---------------------------------------------------------------------------
OBJECTS := $(addprefix $(BUILD)/,$(patsubst %.c,%.o,$(notdir $(C_SOURCES))))
vpath %.c $(sort $(dir $(C_SOURCES)))
OBJECTS += $(addprefix $(BUILD)/,$(patsubst %.s,%.o,$(notdir $(ASM_SOURCES))))
vpath %.s $(sort $(dir $(ASM_SOURCES)))

# Our own code, the bootloader's and the files shared with the application,
# is held to the full warning set; vendor code is not.
LOCAL_OBJECTS := $(addprefix $(BUILD)/,$(patsubst %.c,%.o,\
                   $(notdir $(wildcard src/*.c)) board.c usbd_conf.c syscalls.c))

.PHONY: all
all: $(BUILD)/$(TARGET).elf $(BUILD)/$(TARGET).hex $(BUILD)/$(TARGET).bin

$(BUILD):
	@mkdir -p $@

$(BUILD)/%.o: %.c Makefile | $(BUILD)
	@echo "  CC       bootloader/$(notdir $<)"
	@$(CC) -c $(if $(filter $@,$(LOCAL_OBJECTS)),$(CFLAGS),$(VENDOR_CFLAGS)) \
	   -MMD -MP -MF"$(@:%.o=%.d)" $< -o $@

$(BUILD)/%.o: %.s Makefile | $(BUILD)
	@echo "  AS       bootloader/$(notdir $<)"
	@$(AS) -c $(ASFLAGS) $< -o $@

$(BUILD)/$(TARGET).elf: $(OBJECTS) $(LDSCRIPT) Makefile
	@echo "  LD       bootloader/$(notdir $@)"
	@$(CC) $(OBJECTS) $(LDFLAGS) -o $@
	@$(SIZE) $@

$(BUILD)/%.hex: $(BUILD)/%.elf
	@$(OBJCOPY) -O ihex $< $@

$(BUILD)/%.bin: $(BUILD)/%.elf
	@$(OBJCOPY) -O binary -S $< $@

.PHONY: clean
clean:
	@rm -rf $(BUILD)

-include $(wildcard $(BUILD)/*.d)
