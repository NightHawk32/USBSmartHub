/*
 * Linker script for the USB Smart Hub application on the STM32F405RGT6.
 *
 * 1 MB flash, 128 KB main SRAM (SRAM1 112 KB + SRAM2 16 KB, contiguous) and a
 * separate 64 KB core coupled block. CCM is not used here: it is unreachable
 * from the DMA controllers, and nothing in this firmware is hot enough to
 * warrant the extra section.
 *
 * The first 32 KB of flash belong to the bootloader (bootloader/ld), so the
 * application starts at 0x08008000. The top 16 bytes of SRAM are the reboot
 * mailbox shared with the bootloader and are left out of RAM here so that
 * nothing, the stack included, is ever placed there. Both figures are
 * defined in include/boot_protocol.h and must agree with it.
 */

ENTRY(Reset_Handler)

_estack    = ORIGIN(RAM) + LENGTH(RAM);   /* stack grows down from the top */

_Min_Heap_Size  = 0x200;
_Min_Stack_Size = 0x800;

MEMORY
{
  FLASH (rx)     : ORIGIN = 0x08008000, LENGTH = 1024K - 32K
  RAM   (xrw)    : ORIGIN = 0x20000000, LENGTH = 128K - 16
  CCMRAM (rw)    : ORIGIN = 0x10000000, LENGTH = 64K
}

SECTIONS
{
  .isr_vector :
  {
    . = ALIGN(4);
    KEEP(*(.isr_vector))
    . = ALIGN(4);
  } >FLASH

  /* The image header lives at a fixed offset so the bootloader and the host
     tools can find it without parsing anything. It has its own section so
     scripts/fw_seal.py can replace it in the ELF after linking. */
  ASSERT(ADDR(.isr_vector) + SIZEOF(.isr_vector) <= ORIGIN(FLASH) + 0x200,
         "vector table overlaps the image header")

  .app_header ORIGIN(FLASH) + 0x200 :
  {
    KEEP(*(.app_header))
  } >FLASH

  ASSERT(SIZEOF(.app_header) == 32, "image header must be 32 bytes")

  .text :
  {
    . = ALIGN(4);
    *(.text)
    *(.text*)
    *(.glue_7)
    *(.glue_7t)
    *(.eh_frame)

    KEEP (*(.init))
    KEEP (*(.fini))

    . = ALIGN(4);
    _etext = .;
  } >FLASH

  .rodata :
  {
    . = ALIGN(4);
    *(.rodata)
    *(.rodata*)
    . = ALIGN(4);
  } >FLASH

  .ARM.extab : {
    . = ALIGN(4);
    *(.ARM.extab* .gnu.linkonce.armextab.*)
    . = ALIGN(4);
  } >FLASH

  .ARM : {
    . = ALIGN(4);
    __exidx_start = .;
    *(.ARM.exidx*)
    __exidx_end = .;
    . = ALIGN(4);
  } >FLASH

  .preinit_array :
  {
    . = ALIGN(4);
    PROVIDE_HIDDEN (__preinit_array_start = .);
    KEEP (*(.preinit_array*))
    PROVIDE_HIDDEN (__preinit_array_end = .);
    . = ALIGN(4);
  } >FLASH

  .init_array :
  {
    . = ALIGN(4);
    PROVIDE_HIDDEN (__init_array_start = .);
    KEEP (*(SORT(.init_array.*)))
    KEEP (*(.init_array*))
    PROVIDE_HIDDEN (__init_array_end = .);
    . = ALIGN(4);
  } >FLASH

  .fini_array :
  {
    . = ALIGN(4);
    PROVIDE_HIDDEN (__fini_array_start = .);
    KEEP (*(SORT(.fini_array.*)))
    KEEP (*(.fini_array*))
    PROVIDE_HIDDEN (__fini_array_end = .);
    . = ALIGN(4);
  } >FLASH

  /* Initialised data: stored in flash, copied to RAM by the startup code. */
  _sidata = LOADADDR(.data);

  .data :
  {
    . = ALIGN(4);
    _sdata = .;
    *(.data)
    *(.data*)
    . = ALIGN(4);
    _edata = .;
  } >RAM AT> FLASH

  . = ALIGN(4);
  .bss :
  {
    _sbss = .;
    __bss_start__ = _sbss;
    *(.bss)
    *(.bss*)
    *(COMMON)
    . = ALIGN(4);
    _ebss = .;
    __bss_end__ = _ebss;
  } >RAM

  /* Fails the link rather than the board if RAM ever runs out. */
  ._user_heap_stack :
  {
    . = ALIGN(8);
    PROVIDE ( end = . );
    PROVIDE ( _end = . );
    . = . + _Min_Heap_Size;
    . = . + _Min_Stack_Size;
    . = ALIGN(8);
  } >RAM

  .ARM.attributes 0 : { *(.ARM.attributes) }
}
