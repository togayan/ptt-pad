/* ptt-pad のフラッシュ配置（2MB 想定。bootloader/memory.x と同じ値にすること）
   0x10000000  BOOT2 + ブートローダー（24K まで。この中身はブートローダーのもの）
   0x10006000  BOOTLOADER_STATE (4K)  入れ替えの状態
   0x10007000  FLASH = ACTIVE (128K)  このファームが置かれる場所
   0x10027000  DFU (132K)             PC から送られた新しいファームの置き場（ACTIVE + 4K） */
MEMORY {
    BOOT2            : ORIGIN = 0x10000000, LENGTH = 0x100
    BOOTLOADER_STATE : ORIGIN = 0x10006000, LENGTH = 4K
    FLASH            : ORIGIN = 0x10007000, LENGTH = 128K
    DFU              : ORIGIN = 0x10027000, LENGTH = 132K
    RAM              : ORIGIN = 0x20000000, LENGTH = 264K
}

__bootloader_state_start = ORIGIN(BOOTLOADER_STATE) - ORIGIN(BOOT2);
__bootloader_state_end = ORIGIN(BOOTLOADER_STATE) + LENGTH(BOOTLOADER_STATE) - ORIGIN(BOOT2);

__bootloader_dfu_start = ORIGIN(DFU) - ORIGIN(BOOT2);
__bootloader_dfu_end = ORIGIN(DFU) + LENGTH(DFU) - ORIGIN(BOOT2);
