/* ptt-pad のフラッシュ配置（2MB 想定。app と同じ値にすること）
   0x10000000  BOOT2 (256B) + ブートローダー (24K まで)
   0x10006000  BOOTLOADER_STATE (4K)  入れ替えの状態
   0x10007000  ACTIVE (128K)          いま動くファーム
   0x10027000  DFU (132K)             新しいファームの置き場（ACTIVE + 4K）
   以降 約 1.7MB は空き。ACTIVE を大きくすると入れ替えに時間がかかる（1 ページ 4K ずつ消して書き直すため）。 */
MEMORY
{
  BOOT2            : ORIGIN = 0x10000000, LENGTH = 0x100
  FLASH            : ORIGIN = 0x10000100, LENGTH = 24K - 0x100
  BOOTLOADER_STATE : ORIGIN = 0x10006000, LENGTH = 4K
  ACTIVE           : ORIGIN = 0x10007000, LENGTH = 128K
  DFU              : ORIGIN = 0x10027000, LENGTH = 132K
  RAM              : ORIGIN = 0x20000000, LENGTH = 264K
}

__bootloader_state_start = ORIGIN(BOOTLOADER_STATE) - ORIGIN(BOOT2);
__bootloader_state_end = ORIGIN(BOOTLOADER_STATE) + LENGTH(BOOTLOADER_STATE) - ORIGIN(BOOT2);

__bootloader_active_start = ORIGIN(ACTIVE) - ORIGIN(BOOT2);
__bootloader_active_end = ORIGIN(ACTIVE) + LENGTH(ACTIVE) - ORIGIN(BOOT2);

__bootloader_dfu_start = ORIGIN(DFU) - ORIGIN(BOOT2);
__bootloader_dfu_end = ORIGIN(DFU) + LENGTH(DFU) - ORIGIN(BOOT2);
