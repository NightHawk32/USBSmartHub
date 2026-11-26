###############################################################################
# USB Smart Hub firmware - STM32F405RGT6
#
# Run "make all_sdk_install" in the repository root first; this makefile only
# consumes what lands in ../tools.
#
#     make            build the application, build/usbSmartHub.elf, .hex and
#                     .bin, and the bootloader, bootloader/build/*
#     make size       flash and RAM usage
#     make flash      program bootloader and application over J-Link
#     make flash_app  program only the application over J-Link
#     make erase      mass erase over J-Link
#     make clean
#
# The application is linked to run at 0x08008000 behind a 32 KB bootloader
# (see include/boot_protocol.h and docs/firmware-update.md). After linking,
# its image header is sealed with the size and CRC the bootloader checks, and
# build/usbSmartHub.bin is the file the update tools take.
#
# DEBUG=1 (the default) builds -Og with full debug info. DEBUG=0 builds -Os.
#
# CHANNELS=n caps the number of channels the firmware manages, for a board
# populated with fewer than eight. The count actually reported is detected at
# run time by probing the INA230s, so this is only the upper bound.
#
# SHUNTS=a,b,... gives the sense resistor fitted on each channel in milliohms,
# 0 for none, when a board differs from the 33 mOhm design value, e.g.
# SHUNTS=500,500,500,500,0,0 for a test board. Missing entries are 0.
###############################################################################

TARGET   := usbSmartHub
DEBUG    ?= 1
CHANNELS ?=
SHUNTS   ?=
BUILD    := build

# ---------------------------------------------------------------------------
# Paths. These are exported by the top level makefile; the defaults let this
# makefile also work when invoked directly from the firmware directory.
# ---------------------------------------------------------------------------
ROOT_DIR       ?= $(abspath ..)
TOOLS_DIR      ?= $(ROOT_DIR)/tools
ARM_SDK_DIR    ?= $(firstword $(wildcard $(TOOLS_DIR)/arm-gnu-toolchain-*-arm-none-eabi))
CMSIS_CORE_DIR ?= $(TOOLS_DIR)/cmsis_core
CMSIS_F4_DIR   ?= $(TOOLS_DIR)/cmsis_device_f4
HAL_F4_DIR     ?= $(TOOLS_DIR)/stm32f4xx_hal_driver
USB_DEVICE_DIR ?= $(TOOLS_DIR)/stm32_mw_usb_device

ifeq ($(ARM_SDK_DIR),)
  $(error Arm toolchain not found. Run "make arm_sdk_install" in $(ROOT_DIR))
endif
ifeq ($(wildcard $(HAL_F4_DIR)/Src),)
  $(error STM32 sources not found. Run "make stm32_sdk_install" in $(ROOT_DIR))
endif

PREFIX := $(ARM_SDK_DIR)/bin/arm-none-eabi-
CC     := "$(PREFIX)gcc"
AS     := "$(PREFIX)gcc" -x assembler-with-cpp
OBJCOPY:= "$(PREFIX)objcopy"
SIZE   := "$(PREFIX)size"

# ---------------------------------------------------------------------------
# Sources
# ---------------------------------------------------------------------------
C_SOURCES := \
  src/main.c \
  src/app_header.c \
  src/board.c \
  src/hub_core.c \
  src/ina230.c \
  src/i2c_slave.c \
  src/stm32f4xx_it.c \
  src/syscalls.c \
  src/trace.c \
  src/usbd_conf.c \
  src/usbd_desc.c \
  src/usbd_custom_hid_if.c \
  $(CMSIS_F4_DIR)/Source/Templates/system_stm32f4xx.c

HAL_SOURCES := \
  stm32f4xx_hal.c \
  stm32f4xx_hal_cortex.c \
  stm32f4xx_hal_dma.c \
  stm32f4xx_hal_dma_ex.c \
  stm32f4xx_hal_flash.c \
  stm32f4xx_hal_flash_ex.c \
  stm32f4xx_hal_flash_ramfunc.c \
  stm32f4xx_hal_gpio.c \
  stm32f4xx_hal_i2c.c \
  stm32f4xx_hal_i2c_ex.c \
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

LDSCRIPT := ld/STM32F405RGTx_FLASH.ld

# ---------------------------------------------------------------------------
# Flags
# ---------------------------------------------------------------------------
CPU := -mcpu=cortex-m4
FPU := -mfpu=fpv4-sp-d16
FLOAT_ABI := -mfloat-abi=hard
MCU := $(CPU) -mthumb $(FPU) $(FLOAT_ABI)

C_DEFS := -DUSE_HAL_DRIVER -DSTM32F405xx
ifneq ($(CHANNELS),)
  C_DEFS += -DBOARD_MAX_CHANNELS=$(CHANNELS)u
endif
ifneq ($(SHUNTS),)
  C_DEFS += -DBOARD_SHUNT_MOHM_LIST=$(SHUNTS)
endif

C_INCLUDES := \
  -Iinclude \
  -I$(CMSIS_CORE_DIR)/Include \
  -I$(CMSIS_F4_DIR)/Include \
  -I$(HAL_F4_DIR)/Inc \
  -I$(USB_DEVICE_DIR)/Core/Inc \
  -I$(USB_DEVICE_DIR)/Class/CustomHID/Inc

# -Wundef is left out on purpose: our own translation units pull in the ST
# headers, which test undefined feature macros all over the place.
WARNINGS := -Wall -Wextra -Wshadow -Wdouble-promotion

CFLAGS := $(MCU) $(C_DEFS) $(C_INCLUDES) $(WARNINGS) \
          -std=c11 -ffunction-sections -fdata-sections

ifeq ($(DEBUG),1)
  CFLAGS += -Og -g3 -gdwarf-4 -DDEBUG
else
  CFLAGS += -Os -g
endif

# The vendor sources do not build clean under this warning set, and patching
# them would be lost on the next SDK bump, so only our own code is held to it.
VENDOR_CFLAGS := $(filter-out $(WARNINGS),$(CFLAGS)) -Wall

ASFLAGS := $(MCU) -Wall -fdata-sections -ffunction-sections

# The syscall stubs come from src/syscalls.c rather than nosys.specs, so the
# linker never sees the .gnu.warning sections libnosys carries.
LDFLAGS := $(MCU) -specs=nano.specs -T$(LDSCRIPT) \
           -Wl,-Map=$(BUILD)/$(TARGET).map,--cref -Wl,--gc-sections \
           -Wl,--no-warn-rwx-segments -Wl,--print-memory-usage
LIBS := -lm

# ---------------------------------------------------------------------------
# Objects
# ---------------------------------------------------------------------------
OBJECTS := $(addprefix $(BUILD)/,$(patsubst %.c,%.o,$(notdir $(C_SOURCES))))
vpath %.c $(sort $(dir $(C_SOURCES)))
OBJECTS += $(addprefix $(BUILD)/,$(patsubst %.s,%.o,$(notdir $(ASM_SOURCES))))
vpath %.s $(sort $(dir $(ASM_SOURCES)))

# Anything that did not come out of ./src is vendor code.
LOCAL_OBJECTS := $(addprefix $(BUILD)/,$(patsubst %.c,%.o,$(notdir $(wildcard src/*.c))))

PYTHON ?= python
SEAL   := $(PYTHON) ../scripts/fw_seal.py

.PHONY: all
all: $(BUILD)/$(TARGET).elf bootloader

$(BUILD):
	@mkdir -p $@

$(BUILD)/%.o: %.c Makefile | $(BUILD)
	@echo "  CC       $(notdir $<)"
	@$(CC) -c $(if $(filter $@,$(LOCAL_OBJECTS)),$(CFLAGS),$(VENDOR_CFLAGS)) \
	   -MMD -MP -MF"$(@:%.o=%.d)" $< -o $@

$(BUILD)/%.o: %.s Makefile | $(BUILD)
	@echo "  AS       $(notdir $<)"
	@$(AS) -c $(ASFLAGS) $< -o $@

# Link, then seal: the image header's size and CRC can only be filled in once
# the final contents are known. The .hex and .bin are made from the sealed ELF
# in the same recipe, so no unsealed image is ever left lying around to be
# flashed by mistake. The last step re-checks the shipped .bin the way the
# bootloader will, and leaves a copy named after its version beside it.
#
# --gap-fill 0xFF: the gaps between sections (the largest is between the
# vector table and the header at 0x200) are not in the .hex, so a board
# flashed from it holds erased 0xFF there. The .bin, and so the CRC, have to
# say the same, or the bootloader would refuse a correctly flashed image.
$(BUILD)/$(TARGET).elf: $(OBJECTS) $(LDSCRIPT) Makefile ../scripts/fw_seal.py
	@echo "  LD       $(notdir $@)"
	@$(CC) $(OBJECTS) $(LDFLAGS) $(LIBS) -o $@
	@$(SIZE) $@
	@$(OBJCOPY) -O binary --gap-fill 0xFF $@ $(BUILD)/$(TARGET).raw.bin
	@$(SEAL) --header $(BUILD)/$(TARGET).raw.bin $(BUILD)/$(TARGET).header.bin
	@$(OBJCOPY) --update-section .app_header=$(BUILD)/$(TARGET).header.bin $@
	@rm -f $(BUILD)/$(TARGET).raw.bin $(BUILD)/$(TARGET).header.bin
	@$(OBJCOPY) -O ihex $@ $(BUILD)/$(TARGET).hex
	@$(OBJCOPY) -O binary --gap-fill 0xFF -S $@ $(BUILD)/$(TARGET).bin
	@$(SEAL) --check $(BUILD)/$(TARGET).bin --release-dir $(BUILD)

$(BUILD)/$(TARGET).hex $(BUILD)/$(TARGET).bin: $(BUILD)/$(TARGET).elf ;

.PHONY: bootloader
bootloader:
	@"$(MAKE)" --no-print-directory -C bootloader

.PHONY: size
size: $(BUILD)/$(TARGET).elf
	@$(SIZE) -A -x $<

# ---------------------------------------------------------------------------
# J-Link
# ---------------------------------------------------------------------------
# J-Link Commander is JLinkExe on Linux and macOS. On Windows it is JLink.exe
# and the installer does not put it on PATH, so when none is given use the
# newest install under Program Files, falling back to JLinkExe elsewhere.
# ($(OS) is not reliable here: MSYS make does not import it.) The recipes
# quote the path because of the space in it.
ifeq ($(origin JLINK),undefined)
  JLINK := $(shell ls -d "C:/Program Files/SEGGER"/JLink*/JLink.exe 2>/dev/null | tail -n 1)
endif
ifeq ($(JLINK),)
  JLINK := JLinkExe
endif
JLINK_DEVICE ?= STM32F405RG
JLINK_IF     ?= SWD
JLINK_SPEED  ?= 4000

BL_HEX := bootloader/build/usbSmartHubBoot.hex

# Both images in one session. A board that only ever had the old single image
# at 0x08000000 needs this once; after that the application can be updated
# over USB.
.PHONY: flash
flash: $(BUILD)/$(TARGET).hex bootloader
	@printf 'device %s\nif %s\nspeed %s\nconnect\nhalt\nloadfile %s\nloadfile %s\nr\ng\nqc\n' \
	  "$(JLINK_DEVICE)" "$(JLINK_IF)" "$(JLINK_SPEED)" "$(BL_HEX)" "$(BUILD)/$(TARGET).hex" \
	  > $(BUILD)/flash.jlink
	"$(JLINK)" -nogui 1 -commanderscript $(BUILD)/flash.jlink

.PHONY: flash_app
flash_app: $(BUILD)/$(TARGET).hex
	@printf 'device %s\nif %s\nspeed %s\nconnect\nhalt\nloadfile %s\nr\ng\nqc\n' \
	  "$(JLINK_DEVICE)" "$(JLINK_IF)" "$(JLINK_SPEED)" "$(BUILD)/$(TARGET).hex" \
	  > $(BUILD)/flash_app.jlink
	"$(JLINK)" -nogui 1 -commanderscript $(BUILD)/flash_app.jlink

.PHONY: erase
erase:
	@mkdir -p $(BUILD)
	@printf 'device %s\nif %s\nspeed %s\nconnect\nhalt\nerase\nqc\n' \
	  "$(JLINK_DEVICE)" "$(JLINK_IF)" "$(JLINK_SPEED)" > $(BUILD)/erase.jlink
	"$(JLINK)" -nogui 1 -commanderscript $(BUILD)/erase.jlink

.PHONY: clean
clean:
	@rm -rf $(BUILD)
	@"$(MAKE)" --no-print-directory -C bootloader clean

-include $(wildcard $(BUILD)/*.d)
