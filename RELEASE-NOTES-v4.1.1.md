X360GameHack 2026 v4.1.1

Major feature expansion, bundled xemu integration, full 9-language localization, CoD modding tools, and stability fixes since v4.0.0.

Downloads:
----------------------------------------------------
- X360GameHack-Setup.msi - the installer (recommended: physical Xbox drives and auto update need it)
- X360GameHack-2026-v4.1.1-portable.zip - no install
- SHA256SUMS.txt - to check your download

What's new in v4.1.1:
----------------------------------------------------
- Bundled xemu (v0.8.140): xemu is now shipped directly in the program folder, SHA-256 checked via ToolIntegrity before every launch, and auto-configured in Settings, xemu > Setup, Original Xbox (OG), and Drive Explorer whenever no custom path is set.
- Original Xbox & Drive Explorer expansion:
  - Read existing xemu TOML configs (MCPX boot ROM, BIOS, QCOW2/FATX hard disk, EEPROM, controller mappings), browse QCOW2 images read-only, and view Original Xbox saves & account slots in Saves, Profiles, and Drive Explorer (Install OGX save to image).
  - EEPROM HDD key & 32-byte HMAC-SHA1 ATA unlock password calculation in Drive Explorer and Make Xbox drive.
  - Segmented legacy USB storage support for Pick the IDs.
  - Read-only Mount in Windows / Unmount Windows drive (BETA, requires WinFsp) and Bink video / FastFile opening straight from Drive Explorer.
- CoD FastFiles & CoD Asset Packs:
  - New CoD FastFiles editor for WaW, MW2, MW3, BO1, BO2, and Ghosts (list/extract rawfiles, inspect records, BO2/Ghosts GSC decompiler/compiler checks, and one-click Patch CoD XEX for RGH...).
  - New CoD Asset Packs opener for Ghosts PAK, MW2/MW3 image PAK, BO2 IPAK, and standalone .xmem decompression (32 KiB–2 MiB LZX windows), automatic decoded format detection (.iwi, .dds, .png, .bmp, .wav, .ff, .xex, .xbe, .bik, .ogg, .txt), and same-slot decoded texture/sound replacement.
- XEX, STFS, ISO & NAND tools:
  - XEX Tool: Full 19 optional header details, plus Region & Title Update region patching (PAL, NTSC-U, NTSC-J, All presets and custom hex masks) updating the SHA-1 header digest.
  - X360Packages & Profiles: Custom gamer picture replacement, STFS contents hex editor, Dashboard Theme editor, and grouped save-card section tabs.
  - Xbox ISOs: Consolidated Browse contents (extract, Replace in a new copy, swap files, Play in Xenia) cleanly separated from format conversion.
  - Flash Dumps: Kernel & hypervisor export from base boot stages and dashboard update slots (BETA for Devkit SE/SG stages).
  - Console Extras: LoadModule / UnloadModule over XBDM (BETA).
- Localization, Windows 11 & Linux Wine fixes:
  - Full 9-language translation catalog covering UI tabs, Cheat Engine / Peek Poker, dialogs, tooltips, and all 195 Q & A entries (English, French, Italian, German, Spanish, Japanese, Russian, Portuguese, Simplified Chinese).
  - Automatic unelevated relaunch via Explorer with loop protection, Installer\Diagnose Launch.cmd startup diagnostic, dark-theme panel rendering fixes, and Linux Wine 10.0 compatibility.

Notes on BETA features:
----------------------------------------------------
- Features marked with an orange BETA badge (including live physical Xbox formatting/locking checks, WinFsp mounting, Console module load/unload, Devkit SE/SG kernel stages, and hardware playback of edited CoD packs/saves/themes) are partially verified or pending console/emulator hardware testing. Keep backups before modifying live files or drives.
- Full verification details are recorded in TESTING.md (included).
