X360GameHack 2025-2026

Version 4.1.1 is out - bundled xemu, CoD FastFiles & Asset Packs, Convert 360 Game, XEX region patching, WinFsp drive mounting, Flash kernel export, and full 9-language UI & Q & A translations. Stay tuned here, more coming soon:

https://www.youtube.com/@IcyModz420

Summary:
----------------------------------------------------
- X360GameHack is a free, open-source, all-in-one app for the Xbox 360 and the original Xbox: RGH/JTAG consoles, Bad Update / Bad Avatar ("exploited consoles"), devkits - and now your Xbox hard drives, bundled Xenia Canary and bundled xemu too.
- It makes the everyday jobs simple: install your own backed-up games from ISO or STFS, convert between ISOs / GOD / XEX folders, patch XEX files, manage saves, profiles, title updates and DLC, open and change Xbox hard drives on your PC, inspect Call of Duty fastfiles and asset packs, and play in Xenia or xemu.
- Its own engines read and write the Xbox formats (XEX, STFS, ISO / XISO, Games on Demand, FATX / XTAF drives), checked byte for byte against the trusted tools and real console files.
- It never runs as administrator. The only part that does is the small Disk Reader for physical drives, and only from the installer's protected folder.
- Perfect for RGH sellers to give to their customers with their new RGH.
- X360GameHack is still in production in 2026-2027 as a side hobby. Sorry, I'm a professional painter and body man too - I get tired, and I have other projects.

Security:
----------------------------------------------------
- Never runs as administrator - started elevated on Windows 11, it automatically relaunches unelevated through Explorer (with a loop guard) so the tools it starts never get administrator rights either.
- The only part that runs as administrator is the small Disk Reader for physical Xbox drives. It only runs from the installer's protected folder, starts with a clean environment, loads system DLLs only from Windows' own folder (DLL search order hardening), refuses the Windows disk, and only the real X360GameHack can talk to it.
- Bundled tools (including `xenia_canary.exe` and `xemu.exe`) are verified against known SHA-256 checksums before launch via Settings > Bundled tools.
- Updates are signed: the program checks the signature of the update notice and the size and SHA-256 of every download before anything runs.
- Open Source: Hosted on GitHub, allowing community contributions and vulnerability reporting. Users can submit bug reports or patches via the GitHub Issues page.

About the BETA and BRICKS POSSIBLE labels:
----------------------------------------------------
- Anything with a small orange BETA label has NOT been tested end to end yet. It could have problems - or it could work perfectly fine. If you are not an advanced user, please hold off on BETA features until the next big release.
- Everything without a label has been tested end to end: pressed in the real program and checked against the real thing (a real console, real drives, or the trusted tool's own output). Please report bugs for those first.
- The red BRICKS POSSIBLE label sits on Flash Dumps. Writing a NAND can brick a console. I have plenty of consoles to test on, but with everything else going on I haven't had the time to test the flash tabs yet. Everything there works on a copy and never changes your original dump - keep it as your backup, and only flash a console that is yours.
- The full list of what is tested is in TESTING.md, which comes with the program.

Linux with Wine:
----------------------------------------------------
- Run the portable build with Wine as a regular Linux user. The desktop window and CoD XMem extraction were verified on 64-bit Kali Linux with Wine 10.0 and Wine Mono 9.4.0. See TESTING.md for the current coverage.

Home: (Production Complete)
----------------------------------------------------
![Home](docs/screenshots/01-home.png)

- Drop any file - XEX, package, save, ISO, XBE, fastfile, CoD pack or a whole Xbox drive image - and it opens in the right tab.
- Quick tiles for everything you use most, and your recent files.
- Change the interface language in Settings. English, French, Italian, German, Spanish, Japanese, Russian, Portuguese, and Simplified Chinese are all supported across the UI and Q & A.

XEX Tool: (Production Complete)
----------------------------------------------------
![XEX Tool](docs/screenshots/02-xex-tool.png)

- Title ID, Media ID, version, 19 optional header details, and the key it is encrypted with - read by X360GameHack itself, no command line.
- Encrypt, decrypt, compress and decompress XEX, EXE and DLL files.
- Patch devkit builds of games to work on RGH consoles, change Title / Media IDs, and patch XEX & Title Update regions (PAL, NTSC-U, NTSC-J, All or custom hex masks).

XEX Disassembler: (Production Complete)
----------------------------------------------------
![XEX Disassembler](docs/screenshots/03-xex-disassembler.png)

- A full Xbox 360 PowerPC disassembler (VMX128 included) and a decompiler that shows the C right in the tab.
- Jump to addresses, find, and export the whole game to Ghidra.

Title Updates:
----------------------------------------------------
![Title Updates](docs/screenshots/04-title-updates.png)

- Finds the title updates for your game and puts them in the right folder for your console, USB stick or Xenia.

X360Packages:
----------------------------------------------------
![X360Packages](docs/screenshots/05-x360packages.png)

- Open, verify and extract any package: CON, LIVE and PIRS - saves, DLC, title updates, arcade games, themes.
- Replace, add and delete files inside a package, edit file contents in hex, change names and dual-size custom gamer pictures, edit Dashboard Themes, browse Original Xbox saves, and rehash in one click.

Xbox ISOs:
----------------------------------------------------
![Xbox ISOs](docs/screenshots/06-xbox-isos.png)

- Browse what is inside an Xbox / Xbox 360 ISO (XGD1/2/3), extract selected or all files, replace files in a new copy, swap files, or launch directly in Xenia.
- Extract many ISOs at once in Bulk extract, create XISOs from game folders, or run abgx360 checks.

Convert 360 Game:
----------------------------------------------------
![Convert 360 Game](docs/screenshots/06b-convert-360-game.png)

- Dedicated queue to convert between disc images (ISO), Games on Demand (GOD) packages, and extracted XEX game folders, with optional RGH/JTAG or devkit XEX & package unlocking.

CoD FastFiles: (BETA)
----------------------------------------------------
![CoD FastFiles](docs/screenshots/06c-cod-fastfiles.png)

- Open Xbox 360 `.ff` files from World at War, Modern Warfare 2, Modern Warfare 3, Black Ops, Black Ops II, and Ghosts.
- Inspect and extract raw files, edit scripts with BO2/Ghosts syntax checking and decompiler support, save in place (with `.ff.bak` backup), or run one-click **Patch CoD XEX for RGH...**.

CoD Asset Packs: (BETA)
----------------------------------------------------
![CoD Asset Packs](docs/screenshots/06d-cod-asset-packs.png)

- Browse and extract Ghosts `.pak`, Modern Warfare 2 & 3 image `.pak`, Black Ops II `.ipak`, and standalone `.xmem` streams (32 KiB to 2 MiB LZX windows).
- Compressed XMem entries are listed and extracted already converted with automatic magic-byte format detection (`.iwi`, `.dds`, `.png`, `.bmp`, `.wav`, `.ff`, `.xex`, `.xbe`, `.bik`, `.ogg`, `.txt`), plus same-slot decoded texture and audio replacement in a copy.

Original Xbox (OG):
----------------------------------------------------
![Original Xbox](docs/screenshots/07-original-xbox.png)

- Everything in an XBE header: title, Title ID, region, media types, RAM and CPU clock patches - plus bundled `xemu` pre-configured for launching games and ISOs.

Xenia:
----------------------------------------------------
![Xenia](docs/screenshots/08-xenia.png)

- Your games list, one-click Play, and every Xenia setting with its description (4K, FSR, frame rate and more).
- Install saves, title updates and DLC the way Xenia keeps them - straight from your console, your Xbox drive or a download.

xemu:
----------------------------------------------------
![xemu](docs/screenshots/08b-xemu.png)

- Official `xemu` (`v0.8.140`) is bundled in the application directory and auto-configured in Settings and xemu > Setup.
- Reuse an existing `xemu.toml` (MCPX boot ROM, BIOS, QCOW2/FATX hard disk, EEPROM, SDL controller mappings), browse Original Xbox saves and profiles on your configured disk, and play game folders or XISOs directly.

Saves:
----------------------------------------------------
![Saves](docs/screenshots/09-saves.png)

- Browse every save with its game and profile, rehash and resign in one click (with segmented USB profile ID picking), create a save package, view GPD files, or browse Original Xbox UDATA saves on FATX/QCOW2 images.

Profiles:
----------------------------------------------------
![Profiles](docs/screenshots/10-profiles.png)

- See any Xbox 360 profile: gamertag, games, gamerscore and achievements; change the gamertag and add games by Title ID.
- Browse Original Xbox account slots stored on FATX drive images or xemu hard disks.

Drive Explorer: (Production Complete)
----------------------------------------------------
![Drive Explorer](docs/screenshots/11-drive-explorer.png)
![Drive Explorer partitions](docs/screenshots/11b-drive-explorer-partitions.png)

- Open Xbox 360 and original Xbox hard drives right on your PC - a drive connected by SATA or USB, or a drive image (including read-only QCOW2).
- Select **Mount in Windows** to open the drive read-only in File Explorer. A multi-partition disk shows each partition as a folder. **Unmount Windows drive** releases the drive letter. This BETA feature requires [WinFsp 2026](https://winfsp.dev/).
- Every partition of the drive on one tab, with how much is free. Original Xbox drives open on F:.
- Read and write both kinds: drag files out to Windows, drop files in, rename, delete and make folders. Every change to a real drive is saved in an undo journal first, so Undo changes can put the drive back exactly.
- Compute Original Xbox retail ATA HDD lock passwords (`OGX HDD lock / key...`), view saves & profiles, play Bink videos, open FastFiles directly, back up drives, recover deleted files, and Safely remove.
- Play in Xenia or xemu straight from the drive.
- Tested on 2 live drives: one formatted in an Xbox 360 and used on an RGH, and a 1 TB drive formatted with FATXplorer from a TSOP'd original Xbox.

Neighborhood:
----------------------------------------------------
![Neighborhood](docs/screenshots/12-neighborhood.png)

- Connect to your console over XBDM, browse its drives, upload and download with drag and drop, and launch games.

Console:
----------------------------------------------------
![Console](docs/screenshots/13-console.png)

- Everything about the connected console in one place, including module load/unload (BETA).

Cheat Engine: (Production Complete)
----------------------------------------------------
![Cheat Engine](docs/screenshots/14-peek-poker.png)

- Read, write, search and freeze live console memory over XBDM or in Xenia.

Debugger:
----------------------------------------------------
![Debugger](docs/screenshots/15-debugger.png)

- Breakpoints, stepping, Run to and trace in a game running on your console - over XBDM only.

FTP:
----------------------------------------------------
![FTP](docs/screenshots/16-ftp.png)

- File transfers with Aurora, FSD, XeXMenu, PS3 and PS4.

Console Setup:
----------------------------------------------------
![Console Setup](docs/screenshots/17-console-setup.png)

- Drop in Games on Demand, arcade games, DLC, title updates and saves - each goes to the right Content folder on your USB stick or console, or install Original Xbox saves to an image.

Flash Tools / Flash Dumps: (BRICKS POSSIBLE)
----------------------------------------------------
![Flash Tools](docs/screenshots/18-flash-tools.png)
![Flash Dumps](docs/screenshots/19-flash-dumps.png)

- Open your NAND dumps: board, boot chain, keyvault (with your CPU key), files, and base/dashboard kernel & hypervisor export (BETA) - always on a copy.
- Not yet tested on a console: see "About the BETA and BRICKS POSSIBLE labels" above.

Mods:
----------------------------------------------------
![Mods](docs/screenshots/20-mods.png)

- The mods of X360DeRankTool are built into X360GameHack, and new mods are on the way.
- Paid mods are unlocked with a licence that is tied to your PC. The mod files only come from the licence server, sealed, and only for a licensed PC.

Q & A:
----------------------------------------------------
![Q and A](docs/screenshots/21-q-and-a.png)

- All 195 offline answers for patching, installing, drives, Xenia, xemu and console setup - translated across all 9 languages.

Settings: (Production Complete)
----------------------------------------------------
![Settings](docs/screenshots/22-settings.png)

- 9 interface languages, built-in themes plus custom theme editor, auto-configured Xenia Canary & xemu application paths, update checks, and SHA-256 verification for every bundled tool.
