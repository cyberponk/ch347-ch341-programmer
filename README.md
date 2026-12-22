# CH347 / CH341A Programmer

**Specifically designed for the CH347 V2.13 board with the automatic voltage switch (1.8 V / 3.3 V).** It also works with the CH341A.

Reads, writes and checks serial memory chips (25xx SPI flash, 24xx and 25/95 EEPROM, SPI NAND, 45 DataFlash) with a **CH347 V2.13** or **CH341A** board.
Window and command line, Windows and Linux; English, Chinese and Portuguese. Free software, [GPL-3.0-or-later](LICENSE).

![The main window](docs/window.png)

> **Beta.** Only a few of the 1700 chip types have been tried on real hardware; the window shows which. Make a backup first, and compare the marking on the chip with its data sheet:
> a wrong voltage destroys a chip. There is no warranty.
> If a chip works or doesn't, please report it with *Tools > Report this chip*. Nothing is sent by the program: it opens GitHub in your browser with the text, and you decide there.

It is an independent replacement for the program sold with the YaoJie V2.13 board, written from scratch in C# with Avalonia. The behaviour of the original was studied, no code was copied.
Where the chip data come from: [THIRD-PARTY.md](THIRD-PARTY.md). How to help: [CONTRIBUTING.md](CONTRIBUTING.md).

## Boards
| Board | 25xx voltage | SPI speed | Notes |
|---|---|---|---|
| CH347 V2.13 | 1.8 or 3.3 V, switched by the program | up to 60 MHz | used when both are connected |
| CH341A "MiniProgrammer" | 3.3 V only | about 1.5 MHz, fixed | 1.8 V chips only with a 1.8 V adapter; the program asks |

**Several boards at once:** choose one in the **Programmer** menu, which shows the USB port of each. The choice is remembered. Without a choice a CH347 goes before a CH341A.
A board that another program uses is shown as (locked). When the chosen board is missing, no board of another kind is used instead; the same board in another USB port is recognized.
Two windows can each work with their own board. Command line: `ch347cli boards`, and `--board ch341` or `--board 9.4` (the USB port).

**Before using a CH341A with a valuable chip, measure it.** On many of these boards the supply pin gives 3.3 V but the data pins carry 5 V, which can damage a 3.3 V
chip and what is connected to it. Measure with the socket empty at the MOSI pin (pin 5), or at pin 28 of the CH341A: it should be 3.3 V. Fixes:
[thingino](https://blog.thingino.com/ch341a-programmer-voltage-bug-fix), [voltlog](https://www.voltlog.com/ch341a-programmer-3-3v-fix-voltlog-318/).
The program can't measure this. The CH341A must be in its programmer mode (USB ID 1A86:5512), not in serial port mode (5523); most boards have a jumper for it.

**Another CH347 board:** the program asks once whether yours is the V2.13. Only that one is known to switch the voltage; any other is treated as a 3.3 V board and its pins are left alone
(change it under *Tools > Which CH347 board*, or `ch347cli --board-type v2.13|other`).

## Start
- **Windows 10/11:** `CH347Programmer.exe` from `win-x64`, or `win-x86` for 32-bit Windows; both do the same. Install WCH's driver first (CH341PAR, from [wch-ic.com](https://www.wch-ic.com)); it also brings the
  libraries `CH347DLLA64.DLL` and `CH341DLLA64.DLL` (32 bit: `CH347DLL.DLL`, `CH341DLL.DLL`) that the program uses. The program isn't signed, so Windows may warn at the first start; `SHA256SUMS.txt` lets you check the download.
- **Linux:** `CH347Programmer` from `linux-x64`. Needs `libusb-1.0`; if permission is missing, install `60-ch347.rules`.
- `ch347cli` is the same without a window, for scripts. `--demo` starts either one with a simulated board.

## What was wrong in the original and is fixed here
| Original | Here |
|---|---|
| USB errors ignored: a loose chip or cable gives FF data and "success" | Every transfer is checked, and the chip is asked for its ID again after reading |
| Always writes 256-byte pages; wrong for chips with 32 or 128 | Uses the chip's page size |
| Write-protected chips are never unlocked; erase and write do nothing | Unlocks them, temporarily where the chip allows it, and says so |
| Large chips are left in 4-byte mode, so a board may not boot until power is cut | Mode is switched back |
| One-byte SST chips are sent two bytes per step | Correct programming |
| Auto and Erase wipe the chip even when no file is open | Auto refuses; Erase asks |
| "ID check" does nothing | A wrong chip is refused |
| No warning for a wrong voltage | Asks, and stops a 1.8 V chip at 3.3 V |
| Choosing a chip empties the buffer, even with a file open | Buffer stays |
| Erase time from the list is ignored; fixed waits | Waits for the chip, with a sensible limit |
| Verify counts at most 65535 errors | Full count; differences shown in red |
| HEX checksums | Checked for every line |
| Wrong list entries (GPR25L161B size, page size of W25Q16BV/CV, PCT25 write method) | Corrected |

## New
Write only the changed blocks; read or erase a range; backup before Auto; blank check in Auto; series mode; undo/redo;
compare with a file; CRC32/MD5/SHA-256; chips that aren't in the list but describe themselves (SFDP); own chips;
searchable lists; Read 3x (reads until three readings are identical); a card with contents and partitions of the buffer
(mtdparts, Intel descriptor, coreboot FMAP, ESP32, AppoTech/BuildWin AX32xx cameras, or found by content), each can be saved, replaced or written alone; Portuguese; two-die W25M512; demo mode; command line; Linux. The board goes back to 1.8 V when the program closes.

- **Write** asks with two switches: erase the whole chip first, and verify afterwards. Without erase it first checks that the chip can take the data.
- The backup before Auto is read until two readings are the same, and the file is read back, before anything is erased.
- After two minutes without use the board goes back to 1.8 V (Tools > Back to 1.8 V when idle), but not while a chip is still erasing.
- **Write protection** is lifted before erasing or writing, also the reversed kind (CMP bit). The one-time lock bits of the chip are never written, and the program stops when the status registers don't read the same eight times.
- **Changed blocks and partitions** also work with old chips that have no 4 KB erase or erase more than expected (32, 64 or 256 KB sectors): data that is
  erased along with the block is noticed and put back. If something goes wrong after an erase, the old contents of the block are saved as `rescue_...bin` in the backup folder, or in another one if that doesn't work.
- **Boot loader** card, below the checksums: which boot loaders the buffer holds (U-Boot, SPL, ESP-IDF, barebox, CFE, RedBoot, coreboot, RouterBOOT, GRUB, Breed, PC BIOS, AppoTech/BuildWin BLDR...), with version and address. Editable there; Apply changes only the buffer:
  - *U-Boot settings*, also under Tools. A saved block gets its checksum corrected. Settings built into U-Boot itself can't become longer in total, and it asks first: they are part of the program, so keep a backup.
  - *ESP32 flash mode, size and speed*, with the SHA-256 corrected. Signed boot loaders are not editable.
- **Find**: hex, text, UTF-16, with or without case; next, previous, or a list of all. **Bookmarks** (Ctrl+B) are kept per file, each in its own colour in the hex view and the overview; F2 and Shift+F2 go to the next and the previous one. Next and previous are only enabled when there is something to go to: a search, or a bookmark. To change one, click its colour in the list at the bottom right.
- **Memory modules** (Tools > Memory module): shows and changes the SPD of SDR to DDR5 modules in the buffer: manufacturer, part number, serial number, date, and for DDR3 to DDR5 the main timings. The checksums are corrected.
  The SPD chips of DDR3 to DDR5 can't take the 5 V of the 24xx socket.
- **Security registers** (Tools): reads and writes the three extra registers of Winbond, GigaDevice, BYTe, XTX, Puya, Zbit and similar chips. The old contents are saved first. The program can't lock them for ever, on purpose.
- **Overview** beside the hex view: the surrounding part of the buffer, zoomed out, one line per row and one cell per hex digit (darker = higher). Blue: letters, green: digits and signs, purple: 01-1F, gray: 80-FE, light gray: 00, white: FF; selection, bookmarks and differences are coloured too. Click to go there, drag the box to scroll through the whole buffer.
- **Right click in the hex view**: bookmark, find, go to, fill. Bookmark and Fill take the selected range; Find starts with the selected bytes.
- **Socket** card: where the chosen chip goes. 25xx in the half away from the lever, 24xx in the half beside it (always 5 V there), the notch towards the lever. As in the original program, and the same on the CH341A.
- **Protection and status** (Operation): which part of the chip is write-protected, and permanent locks. Only reads.

## Chip types
| Type | Socket | Notes |
|---|---|---|
| 25 FLASH | 25xx | as in the original, plus about 300 types from IMSProg |
| 24 EEPROM | 24xx | always 5 V |
| 25/95 EEPROM, FRAM | 25xx | no ID, so choose the name; speed fixed at 1.875 MHz; the ones made for 5 V only may not answer at 3.3 V |
| SPI NAND | 25xx | up to 2 Gbit with 2 KB pages; data area only (no spare bytes), the chip's own error correction is used, bad blocks are skipped and reported |
| 45 FLASH (AT45DB) | needs an adapter | different pins than 25xx |

93xx (Microwire) is not possible in these sockets: other pins and another protocol. Larger NAND and NAND with two planes or dies are left out.
`tools/import_chips.py` added the new entries from IMSProg and AsProgrammer.

## Voltages
Every entry has a recommended voltage, shown in the Voltage card. Choosing a 1.8 V chip switches down to 1.8 V at once (always safe); 3.3 V is
always asked first, because a wrong choice destroys a 1.8 V chip. Corrected against the original list: N25Q256A11 is a 1.8 V chip, not 3.3 V;
BY25Q32A and BY25Q40AW are now treated as 1.8 V because their IDs belong to such a family. Warned about: 24xx types rated for 3.6 V in the 5 V
socket (from the data sheets: AT24C02D, AT34C04, S-34C04A, FM24CL64; assumed for the other FM24CL types and S-34C02B).
The list is a recommendation: the marking on the chip and its data sheet decide.

The data sheets of [BY25Q05AW](https://www.byte-semi.com/wp-content/uploads/BY25Q05AW.pdf) and [BY25Q10AW](https://www.byte-semi.com/wp-content/uploads/BY25Q10AW.pdf) give 1.65 to 3.6 V, so 3.3 V in the list is right.
`ch347cli --voltage 3.3` first looks at 1.8 V whether a 1.8 V chip is in the socket, and refuses if so. If the ID belongs to both kinds, name yours with `--chip`.
Own chips (`chips.csv`) can only have 1800, 3300 or 5000 mV.

## Good to know
- Files are opened and saved in the background: when a server doesn't answer, the window stays usable and **Stop** gives up opening.
- A file with Intel HEX or S-record text under another name (`.bin`) is loaded as it is, with a warning. `ch347cli` refuses to write one unless `--raw` is given.
- `ch347cli` checks that a file can be saved before it reads the chip, and doesn't let `--backup` replace the file that is to be written.
- On Windows each file dialog runs in a process of its own (`CH347Programmer.exe --pick`, `FilePicker.cs`). In one process the second dialog can stay invisible for a minute on a mapped network drive, while Windows still searches the network for the first.
- After **Read a range** the buffer holds only that part. Write, Verify, Auto and "changed blocks" then ask whether it belongs at the address it came from or at 0.
- Every block is read twice before it is changed. If the readings differ, the program stops before touching it: a wrong byte from a bad contact would otherwise become permanent.
- The status window reads the second status register only from makers where that command is harmless.
- After the board is pulled out, WCH's DLL goes on answering "ok" with zeros for the pins, even when the board is back. The program recognizes that and connects again by itself.
- Unexpected errors are written to `crash.log` in the settings folder; the window stays open with its data.
- `ch347cli` also knows the chips added under **Tools > Add other chips**.

## Left out
Functions for other YaoJie hardware, which this board can't use: offline projects, firmware update, second channel,
SWD, and 93xx chips. The shop page.

## Tested, and not tested
- Tested: automatic tests (180 for the core, plus the window) of all operations on simulated chips, also with the cable pulled at random moments; the CH341A down to its USB packets, simulated; the window with the simulated board; reading an 8 MB XM25QH64CH on the real
  board under Windows at 3.3 V (with an earlier 32-bit build). The 64-bit version: connecting, board information, ID and `diag` on the real board, without a chip.
- **On a real AT24C256 (5 V)**, 2026-12-22, CH347 board, command line: detect, read three times, erase, write with random and address patterns, change single bytes and
  unaligned ranges, erase a range, blank check, refused writes past the end; everything read back and compared, then the old contents put back.
- **On a real W25Q128JV-IM (16 MB, 3.3 V)**, 2026-12-22, CH347 board: detect, status, reading at all six speeds, whole chip erased, written with random data at 60 MHz and read back,
  unaligned writes, changed bytes and blocks, erasing a range, refused operations, backup and restore; most of it also through the window. Everything compared byte for byte.
- One program per board: a second one (this window or `ch347cli`) says that the board is in use, and the window connects by itself once it is free. Other programs, such as the original, are not kept out.
- **CH341A with the same type of chip (W25Q128JV-IM)**, 2026-12-22, board with the 3.3 V fix, Windows, 64 and 32 bit: 5000 ID reads, reads of every length from 1 to 200, the whole chip
  erased (40 s), written with random data (204 s), verified (132 s) and restored; stopped in the middle of reading, writing and erasing. No wrong byte. Its security registers were written, compared and restored. **Not tried on it: 24xx chips.**
- **Not yet tested on real chips: other 25xx types, other 24xx sizes, 25/95 EEPROM, SPI NAND and 45 FLASH; the check for 1.8 V chips on the CH347 with a real 1.8 V chip; and the current Linux build.**
  Start with a chip you can spare: Detect, Read 3x, then Auto.
- On the real board the voltage pin (GPIO6) always reads high, so the program can't confirm the voltage; it shows what it
  set. The command is the one the original sends. `ch347cli info` without `--voltage` therefore says "unknown".

## Finding faults
- **Tools > Debug log** (off by default) writes every command and answer to `%APPDATA%\CH347Programmer\debug.log` (Linux: `~/.config/CH347Programmer`). Over 4 MB it starts again and keeps one `.old`.
  It holds parts of what the chip contains: look at it before you give it to anybody.
- `ch347cli diag` tries each function of the board by itself; it changes nothing. `--debug` shows the traffic of any command.

## Source
`src/Ch347.Core` USB, chips, files | `src/Ch347.App` window | `src/Ch347.Cli` command line | `tests` | `tools/make_lang.py` texts in English and Chinese, `tools/lang_pt-BR.txt` in Portuguese.
Build: `./build.sh`, with the .NET 10 SDK. Every push is built and tested on GitHub; a tag `v...` makes a draft release. Tests: `dotnet test tests/Ch347.Tests` and `dotnet test tests/Ch347.App.Tests`.
The tests never touch a board that is plugged in. `UI_PART=1/4` ... `4/4` splits the window tests over several processes.

## Credits
Made by [Cyberponk](https://github.com/cyberponk). Chip data from [IMSProg](https://github.com/bigbigmdm/IMSProg) (GPL-3),
[AsProgrammer / UsbAsp-flash](https://github.com/nofeletru/UsbAsp-flash) (MIT) and the Linux kernel's SPI NAND drivers (GPL-2).
When the program is on GitHub, put its address in `Dialogs.Repository` (`src/Ch347.App/Dialogs.cs`); About then shows it.
