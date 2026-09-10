###############################################################################
# USB Smart Hub firmware - STM32F405RGT6
#
# Run "make all_sdk_install" in the repository root first; this makefile only
# consumes what lands in ../tools.
#
#     make            build build/usbSmartHub.elf, .hex and .bin
#     make size       flash and RAM usage
#     make flash      program the board over J-Link
#     make erase      mass erase over J-Link
#     make clean
#
# DEBUG=1 (the default) builds -Og with full debug info. DEBUG=0 builds -Os.
#
# CHANNELS=n caps the number of channels the firmware manages, for a board
# populated with fewer than eight. The count actually reported is detected at
# run time by probing the INA230s, so this is only the upper bound.
###############################################################################

TARGET   := usbSmartHub
DEBUG    ?= 1
CHANNELS ?=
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

.PHONY: all
all: $(BUILD)/$(TARGET).elf $(BUILD)/$(TARGET).hex $(BUILD)/$(TARGET).bin

$(BUILD):
	@mkdir -p $@

$(BUILD)/%.o: %.c Makefile | $(BUILD)
	@echo "  CC       $(notdir $<)"
	@$(CC) -c $(if $(filter $@,$(LOCAL_OBJECTS)),$(CFLAGS),$(VENDOR_CFLAGS)) \
	   -MMD -MP -MF"$(@:%.o=%.d)" $< -o $@

$(BUILD)/%.o: %.s Makefile | $(BUILD)
	@echo "  AS       $(notdir $<)"
	@$(AS) -c $(ASFLAGS) $< -o $@

$(BUILD)/$(TARGET).elf: $(OBJECTS) $(LDSCRIPT) Makefile
	@echo "  LD       $(notdir $@)"
	@$(CC) $(OBJECTS) $(LDFLAGS) $(LIBS) -o $@
	@$(SIZE) $@

$(BUILD)/%.hex: $(BUILD)/%.elf
	@echo "  HEX      $(notdir $@)"
	@$(OBJCOPY) -O ihex $< $@

$(BUILD)/%.bin: $(BUILD)/%.elf
	@echo "  BIN      $(notdir $@)"
	@$(OBJCOPY) -O binary -S $< $@

.PHONY: size
size: $(BUILD)/$(TARGET).elf
	@$(SIZE) -A -x $<

# ---------------------------------------------------------------------------
# J-Link
# ---------------------------------------------------------------------------
JLINK        ?= JLinkExe
JLINK_DEVICE ?= STM32F405RG
JLINK_IF     ?= SWD
JLINK_SPEED  ?= 4000

.PHONY: flash
flash: $(BUILD)/$(TARGET).hex
	@printf 'device %s\nif %s\nspeed %s\nconnect\nhalt\nloadfile %s\nr\ng\nqc\n' \
	  "$(JLINK_DEVICE)" "$(JLINK_IF)" "$(JLINK_SPEED)" "$(BUILD)/$(TARGET).hex" \
	  > $(BUILD)/flash.jlink
	$(JLINK) -nogui 1 -commanderscript $(BUILD)/flash.jlink

.PHONY: erase
erase:
	@mkdir -p $(BUILD)
	@printf 'device %s\nif %s\nspeed %s\nconnect\nhalt\nerase\nqc\n' \
	  "$(JLINK_DEVICE)" "$(JLINK_IF)" "$(JLINK_SPEED)" > $(BUILD)/erase.jlink
	$(JLINK) -nogui 1 -commanderscript $(BUILD)/erase.jlink

.PHONY: clean
clean:
	@rm -rf $(BUILD)

-include $(wildcard $(BUILD)/*.d)
