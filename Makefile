###############################################################################
# USB Smart Hub - top level makefile
#
# SDK bootstrap (downloads pinned toolchains into ./tools, nothing system wide):
#     make arm_sdk_install      Arm GNU Toolchain (arm-none-eabi-gcc)
#     make stm32_sdk_install    CMSIS core, STM32F4 CMSIS device, HAL, USB device
#     make svd_install          STM32F405 SVD, for the debugger's register view
#     make all_sdk_install      all of the above
#     make sdk_clean            remove ./tools and ./downloads
#
# Build:
#     make firmware             build firmware/build/usbSmartHub.elf/.hex/.bin
#     make software             build the PC software (needs the dotnet SDK): the
#                               whole solution on Windows, the daemon on Linux
#     make daemon               publish the headless daemon for this machine, or
#                               for RID=linux-arm64 / linux-x64 / win-x64
#     make selftest             check the update logic and the daemon, no hardware
#     make pytest               run the python client's protocol self test
#     make check_netlist        verify firmware/src/board.c against the netlist
#     make all                  firmware and software
#     make flash                flash bootloader and firmware over J-Link
#     make update               update a hub's firmware over USB (HUB=serial)
#     make size                 report firmware flash and RAM usage
#     make clean                clean both build trees
###############################################################################

export ROOT_DIR  := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
export TOOLS_DIR := $(ROOT_DIR)/tools
export DL_DIR    := $(ROOT_DIR)/downloads
FIRMWARE_DIR     := $(ROOT_DIR)/firmware
SOFTWARE_DIR     := $(ROOT_DIR)/software
PYTHON_DIR       := $(ROOT_DIR)/python

# The make binary may live under a path containing spaces (GnuWin32 sits in
# "C:/Program Files (x86)/..."), so every recursive invocation must be quoted.
SUBMAKE := "$(MAKE)"

# ---------------------------------------------------------------------------
# Host detection
# ---------------------------------------------------------------------------
UNAME_S := $(shell uname -s)
UNAME_M := $(shell uname -m)

ifneq (,$(findstring MINGW,$(UNAME_S)))
  HOST := windows
else ifneq (,$(findstring MSYS,$(UNAME_S)))
  HOST := windows
else ifneq (,$(findstring CYGWIN,$(UNAME_S)))
  HOST := windows
else ifeq ($(UNAME_S),Darwin)
  HOST := macos
else
  HOST := linux
endif

# Archives are unpacked through a small python helper rather than tar(1): GNU
# tar on Windows reads a leading "C:/" as host:path, and it keeps zip and
# tarball handling identical across hosts.
PYTHON ?= python
UNPACK := $(PYTHON) "$(ROOT_DIR)/scripts/unpack.py"

# ---------------------------------------------------------------------------
# Arm GNU Toolchain
# ---------------------------------------------------------------------------
ARM_SDK_VERSION := 14.2.rel1
ARM_SDK_BASEURL := https://developer.arm.com/-/media/Files/downloads/gnu/$(ARM_SDK_VERSION)/binrel

ifeq ($(HOST),windows)
  ARM_SDK_HOST := mingw-w64-i686
  ARM_SDK_EXT  := zip
else ifeq ($(HOST),macos)
  ifeq ($(UNAME_M),arm64)
    ARM_SDK_HOST := darwin-arm64
  else
    ARM_SDK_HOST := darwin-x86_64
  endif
  ARM_SDK_EXT  := tar.xz
else
  ifeq ($(UNAME_M),aarch64)
    ARM_SDK_HOST := aarch64
  else
    ARM_SDK_HOST := x86_64
  endif
  ARM_SDK_EXT  := tar.xz
endif

ARM_SDK_NAME := arm-gnu-toolchain-$(ARM_SDK_VERSION)-$(ARM_SDK_HOST)-arm-none-eabi
ARM_SDK_FILE := $(ARM_SDK_NAME).$(ARM_SDK_EXT)
ARM_SDK_URL  := $(ARM_SDK_BASEURL)/$(ARM_SDK_FILE)
export ARM_SDK_DIR := $(TOOLS_DIR)/$(ARM_SDK_NAME)

# ---------------------------------------------------------------------------
# STM32 sources. These four small standalone ST repositories carry exactly the
# code CubeMX emits, without pulling the multi gigabyte STM32CubeF4 monorepo.
# ---------------------------------------------------------------------------
CMSIS_CORE_REF := v5.9.0
CMSIS_F4_REF   := v2.6.11
HAL_F4_REF     := v1.8.5
USB_DEVICE_REF := v2.11.4

export CMSIS_CORE_DIR := $(TOOLS_DIR)/cmsis_core
export CMSIS_F4_DIR   := $(TOOLS_DIR)/cmsis_device_f4
export HAL_F4_DIR     := $(TOOLS_DIR)/stm32f4xx_hal_driver
export USB_DEVICE_DIR := $(TOOLS_DIR)/stm32_mw_usb_device

ST_BASEURL := https://codeload.github.com/STMicroelectronics

# Register description for the debugger's peripheral view. Not part of any ST
# package, so it is fetched separately.
SVD_URL := https://raw.githubusercontent.com/modm-io/cmsis-svd-stm32/main/stm32f4/STM32F405.svd
export SVD_FILE := $(TOOLS_DIR)/svd/STM32F405.svd

.PHONY: all
all: firmware software

# ---------------------------------------------------------------------------
# SDK installation
# ---------------------------------------------------------------------------
$(DL_DIR) $(TOOLS_DIR):
	@mkdir -p $@

.PHONY: arm_sdk_install
arm_sdk_install: | $(DL_DIR) $(TOOLS_DIR)
	@if [ -f "$(ARM_SDK_DIR)/bin/arm-none-eabi-gcc" ] || \
	    [ -f "$(ARM_SDK_DIR)/bin/arm-none-eabi-gcc.exe" ]; then \
	  echo "==> Arm toolchain already present: $(ARM_SDK_DIR)"; \
	else \
	  echo "==> Installing $(ARM_SDK_NAME)"; \
	  if [ ! -f "$(DL_DIR)/$(ARM_SDK_FILE)" ]; then \
	    echo "  DL       $(ARM_SDK_FILE)"; \
	    curl -fSL --retry 3 --progress-bar \
	         -o "$(DL_DIR)/$(ARM_SDK_FILE).tmp" "$(ARM_SDK_URL)" || exit 1; \
	    mv -f "$(DL_DIR)/$(ARM_SDK_FILE).tmp" "$(DL_DIR)/$(ARM_SDK_FILE)" || exit 1; \
	  fi; \
	  echo "  UNPACK   $(ARM_SDK_FILE)"; \
	  $(UNPACK) "$(DL_DIR)/$(ARM_SDK_FILE)" "$(ARM_SDK_DIR)" --strip 1 || exit 1; \
	  "$(ARM_SDK_DIR)/bin/arm-none-eabi-gcc" --version | head -1; \
	fi

.PHONY: arm_sdk_version
arm_sdk_version:
	@"$(ARM_SDK_DIR)/bin/arm-none-eabi-gcc" --version | head -1

.PHONY: arm_sdk_clean
arm_sdk_clean:
	@rm -rf "$(ARM_SDK_DIR)"

# $(call st_repo,repo-name,git-tag,destination-dir)
define st_repo
	@if [ -f "$(3)/.stamp-$(2)" ]; then \
	  echo "==> $(1) $(2) already present"; \
	else \
	  echo "==> Installing $(1) $(2)"; \
	  if [ ! -f "$(DL_DIR)/$(1)-$(2).tar.gz" ]; then \
	    echo "  DL       $(1)-$(2).tar.gz"; \
	    curl -fSL --retry 3 --progress-bar \
	         -o "$(DL_DIR)/$(1)-$(2).tar.gz.tmp" \
	         "$(ST_BASEURL)/$(1)/tar.gz/refs/tags/$(2)" || exit 1; \
	    mv -f "$(DL_DIR)/$(1)-$(2).tar.gz.tmp" "$(DL_DIR)/$(1)-$(2).tar.gz" || exit 1; \
	  fi; \
	  $(UNPACK) "$(DL_DIR)/$(1)-$(2).tar.gz" "$(3)" --strip 1 || exit 1; \
	  touch "$(3)/.stamp-$(2)"; \
	fi
endef

.PHONY: stm32_sdk_install
stm32_sdk_install: | $(DL_DIR) $(TOOLS_DIR)
	$(call st_repo,cmsis_core,$(CMSIS_CORE_REF),$(CMSIS_CORE_DIR))
	$(call st_repo,cmsis_device_f4,$(CMSIS_F4_REF),$(CMSIS_F4_DIR))
	$(call st_repo,stm32f4xx_hal_driver,$(HAL_F4_REF),$(HAL_F4_DIR))
	$(call st_repo,stm32_mw_usb_device,$(USB_DEVICE_REF),$(USB_DEVICE_DIR))

.PHONY: stm32_sdk_clean
stm32_sdk_clean:
	@rm -rf "$(CMSIS_CORE_DIR)" "$(CMSIS_F4_DIR)" "$(HAL_F4_DIR)" "$(USB_DEVICE_DIR)"

.PHONY: svd_install
svd_install: | $(TOOLS_DIR)
	@if [ -f "$(SVD_FILE)" ]; then \
	  echo "==> SVD already present"; \
	else \
	  echo "==> Installing STM32F405 SVD"; \
	  mkdir -p "$(TOOLS_DIR)/svd" || exit 1; \
	  curl -fSL --retry 3 --progress-bar -o "$(SVD_FILE).tmp" "$(SVD_URL)" || exit 1; \
	  mv -f "$(SVD_FILE).tmp" "$(SVD_FILE)" || exit 1; \
	fi

.PHONY: svd_clean
svd_clean:
	@rm -rf "$(TOOLS_DIR)/svd"

.PHONY: all_sdk_install
all_sdk_install: arm_sdk_install stm32_sdk_install svd_install

.PHONY: sdk_clean
sdk_clean:
	@rm -rf "$(TOOLS_DIR)" "$(DL_DIR)"

# ---------------------------------------------------------------------------
# Firmware
# ---------------------------------------------------------------------------
.PHONY: firmware
firmware:
	@$(SUBMAKE) --no-print-directory -C "$(FIRMWARE_DIR)"

.PHONY: firmware_clean
firmware_clean:
	@$(SUBMAKE) --no-print-directory -C "$(FIRMWARE_DIR)" clean

.PHONY: flash
flash:
	@$(SUBMAKE) --no-print-directory -C "$(FIRMWARE_DIR)" flash

.PHONY: size
size:
	@$(SUBMAKE) --no-print-directory -C "$(FIRMWARE_DIR)" size

# ---------------------------------------------------------------------------
# PC software
# ---------------------------------------------------------------------------
# The WPF application only builds on Windows; elsewhere the daemon and the
# libraries it needs are built on their own.
DAEMON_PROJECT := $(SOFTWARE_DIR)/src/UsbSmartHub.Daemon/UsbSmartHub.Daemon.csproj

.PHONY: software
software:
ifeq ($(HOST),windows)
	@dotnet build "$(SOFTWARE_DIR)/UsbSmartHub.sln" -c Release
else
	@dotnet build "$(DAEMON_PROJECT)" -c Release
endif

# Runtime identifier for "make daemon": this machine unless RID is given.
ifeq ($(HOST),windows)
  HOST_RID := win-x64
else ifeq ($(HOST),macos)
  HOST_RID := osx-$(if $(filter arm64,$(UNAME_M)),arm64,x64)
else ifeq ($(UNAME_M),aarch64)
  HOST_RID := linux-arm64
else ifneq (,$(filter armv7%,$(UNAME_M)))
  HOST_RID := linux-arm
else
  HOST_RID := linux-x64
endif
RID ?= $(HOST_RID)

# Self contained by default, so the target machine needs no .NET runtime: a
# Raspberry Pi gets the folder and runs it. That needs the runtime pack for
# RID, which dotnet downloads once; SELF_CONTAINED=0 publishes against an
# installed .NET 8 runtime instead and stays offline.
SELF_CONTAINED ?= 1
DAEMON_OUT := $(SOFTWARE_DIR)/publish/$(RID)

.PHONY: daemon
daemon:
	@dotnet publish "$(DAEMON_PROJECT)" -c Release -r $(RID) 	  $(if $(filter 1,$(SELF_CONTAINED)),--self-contained,--no-self-contained) 	  -o "$(DAEMON_OUT)"
	@echo "==> $(DAEMON_OUT)/usbsmarthubd"

.PHONY: selftest
selftest:
	@dotnet run --project "$(DAEMON_PROJECT)" -c Release -- selftest 	  $(if $(wildcard $(FIRMWARE_DIR)/build/usbSmartHub.bin),--image="$(FIRMWARE_DIR)/build/usbSmartHub.bin")

# make update                       the only hub attached
# make update HUB=4E9C1B            the one whose serial ends in 4E9C1B
.PHONY: update
update:
	@dotnet run --project "$(DAEMON_PROJECT)" -c Release -- update 	  "$(FIRMWARE_DIR)/build/usbSmartHub.bin" $(if $(HUB),--hub=$(HUB))

.PHONY: software_clean
software_clean:
	-@dotnet clean "$(SOFTWARE_DIR)/UsbSmartHub.sln" -c Release
	@rm -rf "$(SOFTWARE_DIR)"/src/*/bin "$(SOFTWARE_DIR)"/src/*/obj "$(SOFTWARE_DIR)"/publish

# ---------------------------------------------------------------------------
# Python client
# ---------------------------------------------------------------------------
.PHONY: pytest
pytest:
	@cd "$(PYTHON_DIR)" && $(PYTHON) -m usbsmarthub selftest

.PHONY: check_netlist
check_netlist:
	@$(PYTHON) "$(ROOT_DIR)/scripts/check_netlist.py" --dump

.PHONY: pyhubs
pyhubs:
	@cd "$(PYTHON_DIR)" && $(PYTHON) -m usbsmarthub list

.PHONY: clean
clean: firmware_clean software_clean

.PHONY: help
help:
	@sed -n '2,/^####/p' "$(ROOT_DIR)/Makefile" | sed -e '/^####/d' -e 's/^#//' -e 's/^ //'
