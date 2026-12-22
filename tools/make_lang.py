#!/usr/bin/env python3
"""Builds the four language files from the table below: key | English | Simplified Chinese, and lang_pt-BR.txt: key | Portuguese.
Traditional Chinese is made with the small word and character tables at the end. No extra packages needed."""
import json, os, sys

T = r'''
ErrChipList|The chip list has a mistake in line {0}.|芯片列表第 {0} 行有错误。
ErrChipLost|The chip stopped answering. Check that it sits firmly in the socket, then try again.|芯片没有响应。请检查芯片是否接触良好，然后重试。
ErrEepromWrite|The EEPROM did not accept the data at address {0}h. Is it write-protected (WP pin)?|EEPROM 未接受地址 {0}h 处的数据。是否有写保护（WP 引脚）？
ErrEraseFailed|Not erased: address {0}h still holds data. The chip may be write-protected or may not support this erase command.|未擦除：地址 {0}h 仍有数据。芯片可能有写保护，或不支持此擦除命令。
ErrFileEmpty|The file has no data.|文件没有数据。
ErrFileTooBig|The file is too big (limit 256 MB).|文件太大（上限 256 MB）。
ErrFillRange|The range is outside the buffer.|范围超出缓冲区。
ErrHexEnd|The HEX file is incomplete: its end record is missing.|HEX 文件不完整：缺少结束记录。
ErrHexLine|Line {0} is not valid Intel HEX.|第 {0} 行不是有效的 Intel HEX。
ErrHexSum|Line {0} of the HEX file has a wrong checksum. The file is damaged.|HEX 文件第 {0} 行校验和错误，文件已损坏。
ErrMergeCount|Choose at least two files.|请至少选择两个文件。
ErrMergeOverlap|“{0}” overlaps “{1}”. Change a start address.|“{0}”与“{1}”重叠，请修改起始地址。
ErrNoChip|No chip found. Check that it is in the right slot, that pin 1 is on the correct side, and that the voltage is right.|未检测到芯片。请检查插槽、第 1 脚方向和电压是否正确。
ErrNoData|There is no data to write. Open a file first.|没有可写入的数据，请先打开文件。
ErrNoDevice|The programmer is not connected.|编程器未连接。
ErrNoDll|{0} was not found. Install the CH347 driver, or put the file next to this program.|找不到 {0}。请安装 CH347 驱动，或把该文件放在本程序旁边。
ErrNoEeprom|No EEPROM answers. Check that it is in the 24xx slot and the right way round.|没有 EEPROM 响应。请检查是否放在 24xx 插槽且方向正确。
ErrNoLibusb|libusb-1.0 is not installed.|未安装 libusb-1.0。
ErrProtected|The chip is write-protected and could not be unlocked (status {0}h). Its WP pin may be held low.|芯片有写保护且无法解锁（状态 {0}h）。WP 引脚可能被拉低。
ErrRange|The address range is outside the chip ({0}).|地址范围超出芯片容量（{0}）。
ErrTimeout|The chip was still busy after {0} seconds.|芯片在 {0} 秒后仍然忙。
ErrUnstableId|The chip gives a different ID each time. Clean the contacts or choose a lower SPI speed.|每次读到的芯片 ID 不同。请清洁触点或降低 SPI 速度。
ErrUsbAnswer|The programmer gave an unexpected answer. Unplug it, plug it in again and retry.|编程器返回了意外数据。请重新插拔后再试。
ErrUsbBusy|The programmer is in use by another program. Close that one first.|编程器正被其他程序使用。请先关闭该程序。
ErrUsbCode|USB error {0}.|USB 错误 {0}。
ErrUsbDll|The programmer did not carry out a command.|编程器未执行命令。
ErrUsbGone|The programmer was unplugged.|编程器已断开。
ErrUsbPermission|The programmer is connected, but you have no permission to use it. Install the udev rule from the “linux” folder.|编程器已连接，但没有使用权限。请安装“linux”文件夹中的 udev 规则。
ErrUsbShort|Not all data went through USB.|USB 数据传输不完整。
ErrUsbTimeout|The programmer did not answer in time.|编程器响应超时。
ErrVerifyAt|Writing failed at address {0}h: the chip holds something else.|地址 {0}h 写入失败：芯片中的数据不一致。
ErrVoltage|The voltage did not switch.|电压切换失败。
ErrWriteEnable|The chip does not allow writing. Check the contacts, the voltage and the WP pin.|芯片不允许写入。请检查触点、电压和 WP 引脚。
ErrWrongChip|The chip in the socket has ID {0}, but {1} has {2}. Click Detect, or untick “ID check” in the Auto options.|插座中的芯片 ID 为 {0}，而 {1} 的 ID 为 {2}。请点击“检测”，或在自动选项中取消“ID 检查”。
LogBackup|Saving a backup of the chip...|正在备份芯片...
LogBackupOk|Backup saved. {0} s|备份完成。{0} 秒
LogBackupFile|Backup file: {0}|备份文件：{0}
LogBlank|Checking whether the chip is blank...|正在查空...
LogBlankOk|The chip is blank. {0} s|芯片为空。{0} 秒
LogBlankNo|The chip is not blank: first data at address {0}h.|芯片非空：地址 {0}h 处有数据。
LogBlockErase|The chip has no chip-erase command. Erasing block by block.|芯片不支持整片擦除，改为逐块擦除。
LogCapHeader|Capsule file: the {0}h-byte header was left out.|CAP 文件：已去除 {0}h 字节的文件头。
LogCapNoHeader|This .cap file has no recognizable header, so it was loaded unchanged.|该 .cap 文件没有可识别的文件头，已原样载入。
LogErase|Erasing...|正在擦除...
LogEraseOk|Erased. {0} s|擦除完成。{0} 秒
LogEraseContinues|Stopped waiting, but the chip finishes the erase by itself. Leave it in the socket for a minute.|已停止等待，但芯片会自行完成擦除。请让芯片在插座中再停留一分钟。
LogHexOrigin|The HEX file starts at {0}h. That address is now 0.|HEX 文件起始地址为 {0}h，已作为 0 地址载入。
LogIdCheck|Checking the chip ID...|正在检查芯片 ID...
LogIdCheckOk|The chip ID is right. {0} s|芯片 ID 正确。{0} 秒
LogIdDiffers|The chip in the socket has ID {0}, not that of {1} ({2}).|插座中的芯片 ID 为 {0}，不是 {1} 的 ID（{2}）。
LogIdUnknown|The chip gives no ID, so it can't be checked.|芯片没有返回 ID，无法检查。
LogUnlocked|The chip was write-protected (status {0}h). The protection has been removed.|芯片有写保护（状态 {0}h），已解除保护。
LogUnlockedTemp|The chip was write-protected (status {0}h). Unlocked until the next power-up.|芯片有写保护（状态 {0}h），已临时解锁（断电后恢复）。
LogVerify|Verifying...|正在校验...
LogVerifyOk|Verified: the chip matches the buffer. {0} s|校验成功：芯片与缓冲区一致。{0} 秒
LogVerifyFail|Verify failed. Bytes that differ: {0}. First at {1}h: buffer {2}, chip {3}.|校验失败：{0} 个字节不同。首个地址 {1}h：缓冲区 {2}，芯片 {3}。
LogWrite|Writing...|正在写入...
LogWriteOk|Written. {0} s|写入完成。{0} 秒
LogRead|Reading...|正在读取...
LogReadOk|Read {1}. {0} s|已读取 {1}。{0} 秒
LogSmart|Writing the changed blocks...|正在写入有变化的块...
LogSmartOk|{1} of {2} blocks changed and verified. {0} s|{2} 个块中已更新并校验 {1} 个。{0} 秒
LogEraseRange|Erasing {0}h to {1}h...|正在擦除 {0}h 到 {1}h...
LogEraseRangeOk|The range is erased. {0} s|指定范围已擦除。{0} 秒
LogConnected|Programmer connected: {0}, S/N {1}.|编程器已连接：{0}，序列号 {1}。
LogDisconnected|Programmer disconnected.|编程器已断开。
LogVoltage|Voltage for 25xx chips: {0}.|25xx 芯片电压：{0}。
LogOpened|Opened {0} ({1}).|已打开 {0}（{1}）。
LogSaved|Saved {0} ({1}).|已保存 {0}（{1}）。
LogSelected|Chip: {0} {1}, {2}.|芯片：{0} {1}，{2}。
LogDetected|Found {0} {1}, {2}. ID {3}.|检测到 {0} {1}，{2}。ID {3}。
LogDetectedMany|ID {0} belongs to {1} chips. Choose the one printed on your chip.|ID {0} 对应 {1} 种芯片，请按芯片丝印选择。
LogDetectedSfdp|ID {0} is not in the list, but the chip describes itself: {1}.|列表中没有 ID {0}，但芯片自带参数：{1}。
LogDetectedUnknown|A chip answers with ID {0}, but it is not in the list. Choose a similar chip by hand.|芯片返回 ID {0}，但不在列表中。请手动选择类似芯片。
LogUniqueId|Factory number: {0}|出厂唯一编号：{0}
LogSizeDiffers|The chip reports {0}, but the list says {1}.|芯片报告容量为 {0}，但列表中为 {1}。
LogEepromAnswers|An EEPROM answers in the 24xx slot. It has no ID: choose its name in the list.|24xx 插槽中有 EEPROM 响应。它没有 ID，请在列表中选择型号。
LogNoChip18|No chip found at 1.8 V. If yours is a 3.3 V chip, switch to 3.3V and try again.|1.8V 下未检测到芯片。如果是 3.3V 芯片，请切换到 3.3V 后重试。
LogStopped|Stopped.|已停止。
LogFail|Failed: {0}|失败：{0}
LogAutoOk|Auto finished. {0} s|自动操作完成。{0} 秒
LogTooBig|The file ({0}) is bigger than the chip ({1}).|文件（{0}）大于芯片容量（{1}）。
LogMerged|{0} files merged, {1}.|已合并 {0} 个文件，{1}。
LogCompareSame|The buffer and the file are the same.|缓冲区与文件相同。
LogCompareDiff|Bytes that differ: {0}. First at {1}h. The differences are marked red.|{0} 个字节不同，首个地址 {1}h。差异以红色标出。
LogWaiting|Waiting for the next chip. Click Stop to end.|等待下一颗芯片。点击“停止”结束。
LogRemoveChip|Take the chip out.|请取出芯片。
LogDemo|Demo mode: a simulated board and chip. Nothing real is changed.|演示模式：模拟的编程器和芯片，不会改动真实芯片。
AppTitle|CH347 Programmer|CH347 编程器
MenuFile|_File|文件(_F)
MenuProgrammer|_Programmer|编程器(_P)
MenuBuffer|_Buffer|缓冲区(_B)
MenuOperation|_Operation|操作(_O)
MenuAutoOptions|_Auto options|自动选项(_A)
MenuTools|_Tools|工具(_T)
MenuLanguage|_Language|语言(_L)
MenuHelp|_Help|帮助(_H)
Open|Open|打开
OpenDots|Open...|打开...
Save|Save|保存
SaveAs|Save as...|另存为...
Merge|Merge files...|合并文件...
Insert|Load a file at an address...|将文件载入指定地址...
Exit|Exit|退出
Undo|Undo|撤销
Redo|Redo|重做
Fill|Fill|填充
FillDots|Fill...|填充...
Find|Find|查找
FindDots|Find...|查找...
FindNext|Find next|查找下一个
Goto|Go to...|跳转...
Auto|Auto|自动
Blank|Blank check|查空
Erase|Erase|擦除
Write|Write|写入
Read|Read|读取
Verify|Verify|校验
Stop|Stop|停止
Detect|Detect|检测
SmartWrite|Write changed blocks only|仅写入变化的块
ReadRange|Read a range...|读取指定范围...
EraseRange|Erase a range...|擦除指定范围...
Series|Series: Auto for each new chip|批量：每颗新芯片自动操作
SpiSpeed|SPI speed|SPI 速度
IdCheck|ID check|ID 检查
BackupFirst|Save a backup first|先保存备份
Compare|Compare buffer with a file...|缓冲区与文件比较...
Checksums|Checksums...|校验值...
DeviceInfo|Programmer info...|编程器信息...
UserChips|Add other chips...|添加其他芯片...
DebugLog|Debug log|调试日志
OpenDebugLog|Open the debug log|打开调试日志
Demo|Demo mode (no hardware)|演示模式（无需硬件）
Manual|How to use|使用说明
About|About|关于
Chip|Chip|芯片
Type|Type:|类型：
Manufacturer|Manufacturer:|厂商：
Name|Name:|型号：
SelectType|Select type|选择类型
SelectManufacturer|Select manufacturer|选择厂商
SelectChip|Select chip|选择型号
ChipInfo|Chip info|芯片信息
Size|Size:|容量：
PageSize|Page size:|页大小：
Voltage|Voltage:|电压：
ChipId|ID:|ID：
VoltageSwitch|Voltage|电压
Clear|Clear|清零
Counts|Good: {0}   Failed: {1}|成功：{0}   失败：{1}
Online|Connected|已连接
Offline|Not connected|未连接
BoardLocked|(locked)|（已锁定）
BoardAway|(not connected)|（未连接）
BoardNone|No programmer connected|未连接编程器
ErrBoardAway|The chosen programmer ({0}) is not connected. Connect it, or choose another one in the Programmer menu.|所选编程器（{0}）未连接。请连接它，或在“编程器”菜单中选择另一个。
OnlineBusy|In use by another program|正被其他程序使用
Checksum|Checksum: {0}h|校验和：{0}h
BufferSize|Buffer: {0}|缓冲区：{0}
Cursor|Address: {0}h|地址：{0}h
Ok|OK|确定
Cancel|Cancel|取消
Yes|Yes|是
No|No|否
Close|Close|关闭
Add|Add...|添加...
Remove|Remove|移除
StartAddress|Start address (hex):|起始地址（十六进制）：
Length|Length (hex):|长度（十六进制）：
FillValue|Value (hex):|值（十六进制）：
Random|Random|随机
FindWhat|Find:|查找内容：
AsHex|Hex bytes|十六进制
AsText|Text|文本
GotoAddress|Address (hex):|地址（十六进制）：
BadAddress|That is not a valid address.|地址无效。
BadHex|Enter pairs of hex digits, for example 55 AA.|请输入成对的十六进制数，例如 55 AA。
NotFound|Not found.|未找到。
SearchHint|Name, manufacturer or ID|型号、厂商或 ID
FindChip|Find a chip|查找芯片
ChooseChip|Which chip is it?|是哪一种芯片？
UnsavedAsk|The buffer has changes that aren't saved. Continue without saving?|缓冲区有未保存的更改。不保存并继续？
EraseAsk|Erase the whole chip? All its data will be lost.|擦除整片芯片？所有数据将丢失。
EraseRangeAsk|Whole blocks are erased: {0}h to {1}h. Continue?|按整块擦除：{0}h 到 {1}h。继续？
VoltageUpAsk|Switch to 3.3 V? This destroys a 1.8 V chip. Check the marking on the chip first.|切换到 3.3V？这会损坏 1.8V 芯片。请先核对芯片丝印。
VoltageHighAsk|{0} is a 1.8 V chip, but the board gives 3.3 V. Switch to 1.8 V now?|{0} 是 1.8V 芯片，但当前电压为 3.3V。现在切换到 1.8V？
VoltageLowAsk|{0} is a 3.3 V chip, but the board gives 1.8 V. Switch to 3.3 V now? Only say yes if the chip in the socket really is a 3.3 V one.|{0} 是 3.3V 芯片，但当前电压为 1.8V。现在切换到 3.3V？请确认插座中的芯片确实是 3.3V。
VoltageHighStop|{0} is a 1.8 V chip and the board gives 3.3 V.|{0} 是 1.8V 芯片，而当前电压为 3.3V。
TooBigAsk|The buffer ({0}) is bigger than the chip ({1}). Use only the first {1}?|缓冲区（{0}）大于芯片容量（{1}）。只使用前 {1}？
SelectChipFirst|Select a chip first.|请先选择芯片。
MergeTitle|Merge files|合并文件
MergeHint|Set the start address of each file. Gaps get the fill value.|设置每个文件的起始地址，空隙用填充值填充。
DropHint|Open a file, drop one here, or read a chip.|打开文件、拖放文件到此处，或读取芯片。
UserChipsText|Add your own chips to this file, one per line. They appear after a restart.\n{0}|可在此文件中添加自定义芯片，每行一个，重启后生效。\n{0}
AboutText|CH347 Programmer {0}\n\nAn open rewrite of the YaoJie “CH347 High-Speed Programmer” for the V2.13 board.\nThe complete source code comes with it.|CH347 编程器 {0}\n\n为耀杰 V2.13 编程器重新编写的开源版本，\n附带完整源代码。
ManualText|1. Put the chip in the socket and click Detect. The board starts at 1.8 V, which is safe for every chip.\n2. If your chip is a 3.3 V one, choose 3.3V. 24xx chips always get 5 V. (A CH341A programmer can't switch the voltage: only use it for 3.3 V chips.)\n3. Click Read 3x and save the file. That is your backup, read until three readings were the same.\n4. Open the file you want to write and click Auto. It checks the ID, erases, writes and verifies. Choose the steps under Auto options.\n\nHex view: type to change bytes, Tab switches between hex and text, Ctrl+Z undoes, Ctrl+F searches, Ctrl+B sets a bookmark. After a failed verify, the bytes that differ are red.\n\n“Write changed blocks only” leaves the rest of the chip as it is and is much faster for small changes. The card at the bottom right shows the partitions of the buffer; each can be saved, replaced or written on its own. U-Boot settings found there can be edited; the checksum is corrected.|1. 将芯片放入插座，点击“检测”。编程器初始为 1.8V，对所有芯片都安全。\n2. 如果是 3.3V 芯片，请选择 3.3V。24xx 芯片始终为 5V。（CH341A 编程器无法切换电压，只能用于 3.3V 芯片。）\n3. 点击“读取 3 次”并保存文件，这就是备份：会一直读取到三次结果一致。\n4. 打开要写入的文件，点击“自动”：检查 ID、擦除、写入并校验。可在“自动选项”中选择步骤。\n\n十六进制视图：直接输入可修改字节，Tab 在十六进制与文本之间切换，Ctrl+Z 撤销，Ctrl+F 查找，Ctrl+B 设置书签。校验失败后，不同的字节显示为红色。\n\n“仅写入变化的块”不改动芯片的其余部分，小改动时快得多。右下角的卡片显示缓冲区中的分区，每个分区都可以单独保存、替换或写入。其中的 U-Boot 环境变量可以编辑，校验和会自动修正。
ErrNoSpiEeprom|No 25/95 EEPROM answers. Check the slot, pin 1 and the voltage. Types made for 5 V may not work at 3.3 V.|没有 25/95 EEPROM 响应。请检查插槽、第 1 脚方向和电压。5V 型号在 3.3V 下可能无法工作。
ErrDataFlashPage|This chip is set to {1}-byte pages, but the chosen type has {0}. Choose the other entry of this chip in the list.|该芯片设置为 {1} 字节页，而所选型号为 {0} 字节。请在列表中选择该芯片的另一个条目。
ErrNandEcc|The chip's error correction could not be turned on.|无法开启芯片的纠错功能。
LogNandEcc|The page at {0}h has more errors than the chip can correct. Its data is not reliable.|地址 {0}h 处的页错误过多，芯片无法纠正，数据不可靠。
LogNandEccSum|Pages with errors that could not be corrected: {0}.|无法纠正的页数：{0}。
LogBadBlock|The block at {0}h is marked bad in this chip and is skipped. Data the buffer has there is not in the chip.|地址 {0}h 处的块在该芯片中标记为坏块，已跳过。缓冲区中该处的数据没有写入芯片。
LogReadTry|Reading number {0}...|第 {0} 次读取...
LogReadRetry|This reading failed and is tried again: {0}|本次读取失败，正在重试：{0}
LogReadSame|CRC32 {0}: {1} of {2} matching readings.|CRC32 {0}：已有 {1}/{2} 次读取一致。
LogReadDiffers|CRC32 {0}: different from the readings before ({1} of {2}). The contact may be bad.|CRC32 {0}：与之前的读取不同（{1}/{2}）。可能接触不良。
LogRead3Ok|Three identical readings, so the data is right: {1}. {0} s|三次读取一致，数据正确：{1}。{0} 秒
LogReadBlank|Everything read is FF: the chip is blank, or it has no proper contact.|读到的全部是 FF：芯片为空，或接触不良。
LogSpiEepromAnswers|A 25/95 EEPROM answers in the 25xx slot. It has no ID: choose its name in the list.|25xx 插槽中有 25/95 EEPROM 响应。它没有 ID，请在列表中选择型号。
LogPart|Writing “{0}” ({1}h to {2}h)...|正在写入“{0}”（{1}h 到 {2}h）...
LogPartOk|“{3}” written and verified: {1} of {2} blocks changed. {0} s|“{3}”已写入并校验：{2} 个块中更新了 {1} 个。{0} 秒
LogPartSaved|“{0}” saved as {1}.|“{0}”已保存为 {1}。
LogPartLoaded|{1} loaded into “{0}” in the buffer. Click Write next to it to put it in the chip.|{1} 已载入缓冲区的“{0}”。点击旁边的“写入”可写入芯片。
Read3|Read 3x|读取 3 次
HintOpen|Open a file. You can also drop one on the window.|打开文件，也可以拖放到窗口。
HintSave|Save the buffer to a file.|将缓冲区保存到文件。
HintFill|Fill the buffer or a part of it with one value or random bytes. The chip is not changed.|用一个值或随机数据填充缓冲区或其一部分，不改动芯片。
HintAuto|Do the steps ticked under Auto options, one after the other: ID check, backup, erase, blank check, write, verify.|依次执行“自动选项”中勾选的步骤：ID 检查、备份、擦除、查空、写入、校验。
HintBlank|Check whether the chip is empty (all bytes FF). Changes nothing.|检查芯片是否为空（全部为 FF），不改动芯片。
HintErase|Erase the whole chip. Asks first.|擦除整片芯片，会先询问。
HintWrite|Write the buffer to the chip. Asks whether to erase first and verify afterwards.|将缓冲区写入芯片。会询问是否先擦除以及写入后校验。
HintRead|Read the whole chip into the buffer.|将整片芯片读入缓冲区。
HintRead3|Read again and again until three readings are identical. Failed readings are repeated until you click Stop.|反复读取，直到三次结果一致。读取失败会一直重试，直到点击“停止”。
HintVerify|Compare the chip with the buffer. Differences are marked red.|比较芯片与缓冲区，差异以红色标出。
HintStop|Stop the current operation.|停止当前操作。
Recommended|Recommended for {0}: {1}|{0} 推荐电压：{1}
VoltageFixed|5 V (fixed)|5V（固定）
VoltageFixedNote|The 24xx slot always gives 5 V.|24xx 插槽始终为 5V。
VoltageMax36|{0} is rated for 3.6 V at most. The 5 V of this slot can destroy it.|{0} 最高额定电压为 3.6V，该插槽的 5V 可能会损坏它。
VoltageMax36Ask|{0} is rated for 3.6 V at most, but the 24xx slot always gives 5 V. That can destroy the chip. Continue anyway?|{0} 最高额定电压为 3.6V，但 24xx 插槽始终为 5V，可能会损坏芯片。仍要继续？
VoltageNeeds5|{0} is made for 5 V. This slot gives 3.3 V at most, so it may not answer.|{0} 为 5V 芯片。该插槽最高 3.3V，因此可能没有响应。
DataFlashPins|AT45 chips have other pins than 25xx chips. Never put one straight into the slot: use a wired adapter.|AT45 芯片的引脚与 25xx 不同，切勿直接插入插槽，请使用转接线。
SpeedFixed|1.875 MHz, fixed for this type|1.875 MHz，该类型固定
AutoSetup|What should Auto do?|自动操作要做什么？
AutoSetupText|Auto runs these steps one after the other. You can change them later under Auto options.|自动操作会依次执行以下步骤。以后可在“自动选项”中更改。
AutoNothing|Tick at least one step.|请至少勾选一个步骤。
AutoAsk|Auto will change the chip {0}.\n\nSteps: {1}\n\nWhat the chip holds now will be lost. Continue?|自动操作将更改芯片 {0}。\n\n步骤：{1}\n\n芯片中现有的数据将丢失。继续？
AutoAskNoBackup|“Save a backup first” is off.|“先保存备份”未开启。
SeriesAsk|This is repeated for every chip you put in, without asking again.|此操作会对之后放入的每颗芯片重复执行，不再询问。
Start|Start|开始
Info|Data in the buffer|缓冲区中的数据
InfoEmpty|Read a chip or open a file to see its checksums and partitions here.|读取芯片或打开文件后，此处会显示校验值和分区。
InfoSource|From|来源
InfoChip|read from {0}|读取自 {0}
InfoEdited|(changed)|（已更改）
InfoSize|Size|大小
InfoUsed|In use|已使用
InfoUsedText|{0} % is not FF|{0}% 不是 FF
InfoFits|Chip|芯片
InfoFitsYes|same size as {0}|与 {0} 大小相同
InfoFitsNo|differs from {0} by {1}: check the type|与 {0} 相差 {1}：请核对型号
InfoTable|Partitions ({0})|分区（{0}）
InfoFound|Found contents (no partition table)|识别到的内容（无分区表）
InfoNone|No partitions recognized.|未识别到分区。
PartGoTo|Show this part in the hex view|在十六进制视图中显示此部分
BaseAsk|The data in the buffer is a part that was read from address {0}h. Use it at that address?\n\nNo: use it at the start of the chip (address 0).|缓冲区中的数据是从地址 {0}h 读取的一部分。使用该地址？\n\n选“否”则从芯片开头（地址 0）开始。
CopyTooBig|Too much for the clipboard (limit 4 MB). Save it as a file instead.|超出剪贴板上限（4 MB），请改为保存文件。
ErrClipboard|The clipboard is in use by another program. Try again.|剪贴板正被其他程序使用，请重试。
ErrUnexpected|Unexpected error: {0} Your data is still here. Details: {1}|意外错误：{0} 数据仍保留。详情：{1}
PartSave|Save as a file...|另存为文件...
PartLoad|Load a file into it...|载入文件...
PartWriteHint|Write only this part to the chip|仅将此部分写入芯片
PartWriteAsk|Write only “{0}” to the chip?\n\nAddress {1}h to {2}h ({3}) in {4} gets what the buffer holds there. The rest of the chip stays as it is.|仅将“{0}”写入芯片？\n\n{4} 的地址 {1}h 到 {2}h（{3}）将写入缓冲区中的对应数据，芯片其余部分保持不变。
PartSizeWarn|Careful: the buffer ({0}) and the chip ({1}) differ in size. Are you sure this image belongs to this chip?|注意：缓冲区（{0}）与芯片（{1}）大小不同。确定该镜像属于此芯片吗？
PartTooBig|The file ({0}) is bigger than “{1}” ({2}).|文件（{0}）大于“{1}”（{2}）。
PartSmallAsk|The file ({0}) is smaller than “{1}” ({2}). Fill the rest of it with FF?|文件（{0}）小于“{1}”（{2}）。用 FF 填充其余部分？
OnlineTo|Connected to {0} (v{1})|已连接到 {0}（v{1}）
SearchList|Type to search|输入以搜索
AboutBy|Made by {0}|作者：{0}
AboutSource|Source code and new versions|源代码与新版本
AboutThanks|With thanks to IMSProg, AsProgrammer (UsbAsp-flash) and the Linux kernel, whose chip data was used, and to YaoJie and WCH for the hardware and its driver.|感谢 IMSProg、AsProgrammer（UsbAsp-flash）和 Linux 内核提供的芯片数据，以及耀杰和 WCH（沁恒）的硬件与驱动。
InfoText|Name: {0}\nSerial number: {1}\nFirmware: {2}\nDriver: {3}\nVoltage for 25xx chips: {4}|名称：{0}\n序列号：{1}\n固件：{2}\n驱动：{3}\n25xx 芯片电压：{4}
ErrVoltageFixed|The {0} can't switch the voltage: it always gives {1} V.|{0} 无法切换电压，始终为 {1} V。
ErrReadsDiffer|The chip gives different data each time it is read. Clean the contacts or choose a lower SPI speed.|每次从芯片读到的数据不同。请清洁触点或降低 SPI 速度。
ErrNotBlank|The chip holds other data at or after {0}h, so it has to be erased first. Nothing was written.|芯片在地址 {0}h 或其后有其他数据，必须先擦除。未写入任何内容。
ErrBackupFile|The backup file {0} doesn't hold what was read. The chip was not changed.|备份文件 {0} 与读取的数据不一致。芯片未被改动。
LogNoSmallErase|This chip has no 4 KB erase. Using larger blocks; the data around the change is kept.|该芯片不支持 4 KB 擦除，改用较大的块；周围的数据会保留。
LogErasesMore|This chip erases more than {0} at once. The data around it has been put back; going on with larger blocks.|该芯片一次擦除的范围大于 {0}。周围的数据已恢复，改用较大的块继续。
LogRoom|Checking that the chip can take the data without an erase...|正在检查芯片能否不擦除直接写入...
LogRoomOk|There is room for the data. {0} s|可以写入。{0} 秒
ErrChipVoltage|Line {0} of the chip list: the voltage {1} is not possible. It must be 1800, 3300 or 5000.|芯片列表第 {0} 行：电压 {1} 无效，必须是 1800、3300 或 5000。
ErrCantSave|A file can't be saved under this name: {0}|无法以此名称保存文件：{0}
VoltageRaiseStop|The chip is a 1.8 V type ({0}), so the board stays at 1.8 V. 3.3 V would destroy it.|该芯片是 1.8V 类型（{0}），因此保持 1.8V。3.3V 会损坏芯片。
LogLooksHex|This file holds Intel HEX text but isn't named .hex, so it was loaded as it is. Rename it to .hex to get the data in it.|此文件是 Intel HEX 文本，但后缀不是 .hex，因此已原样载入。请改名为 .hex 后再打开。
LogLooksSrec|This file holds Motorola S-record text, which this program can't convert. It was loaded as it is. Convert it to .bin or .hex first.|此文件是 Motorola S-record 文本，本程序无法转换，已原样载入。请先转换为 .bin 或 .hex。
LogFileWait|Waiting for {0}...|正在等待 {0}……
VoltageRaiseShared|This ID belongs to 1.8 V chips ({0}) and to 3.3 V chips ({1}). Name yours, then the board gives the right voltage. It stays at 1.8 V until then.|该 ID 同时对应 1.8V 芯片（{0}）和 3.3V 芯片（{1}）。请指定芯片型号；在此之前保持 1.8V。
Tested|Tested:|测试情况：
TestedYes|yes|已测试
TestedHere|worked here|本机成功
TestedRead|reading only|仅测试读取
TestedNo|not yet|尚未测试
TestedTip|Nobody has reported yet that this chip works. Its data come from the chip list. A report helps the next user: Tools > Report this chip.|还没有人报告此芯片可用，其数据来自芯片列表。您的报告可以帮助其他用户：工具 > 报告此芯片。
UntestedAsk|Nobody has reported yet that writing {0} works. Its size, commands and voltage come from the chip list and could be wrong.\n\nCompare the marking and the data sheet, and make a backup first (Read 3x). Go on?|还没有人报告 {0} 可以成功写入。其容量、命令和电压来自芯片列表，可能有误。\n\n请核对芯片丝印和数据手册，并先做备份（读取 3 次）。继续吗？
GoOn|Go on|继续
BoardDots|Which CH347 board...|CH347 编程器型号...
BoardAsk|Is this CH347 board the YaoJie V2.13, which can switch between 1.8 V and 3.3 V?\n\nOn another board the program can't switch the voltage. A 1.8 V chip would then get 3.3 V, which destroys it. If you aren't sure, answer No.\n\nThis is asked only once. You can change it under Tools > Which CH347 board.|这块 CH347 编程器是可以切换 1.8V 和 3.3V 的 YaoJie V2.13 吗？\n\n在其他编程器上，本程序无法切换电压，1.8V 芯片会得到 3.3V 而损坏。如不确定，请选择“否”。\n\n只询问一次。可在 工具 > CH347 编程器型号 中修改。
LogOtherBoard|This CH347 board counts as one without a voltage switch: 3.3 V. Don't put a 1.8 V chip in without a 1.8 V adapter. To change that: Tools > Which CH347 board.|此 CH347 编程器按无电压切换处理：3.3V。没有 1.8V 转接座时请勿放入 1.8V 芯片。修改：工具 > CH347 编程器型号。
ReportDots|Report this chip...|报告此芯片...
AskReports|Offer reports for new chips|新芯片测试后提示报告
ReportIntro|A report about {0} for the project on GitHub, so that others know whether it works.|向 GitHub 项目报告 {0} 的情况，让其他人知道它是否可用。
ReportWorked|{0} was written and compared without an error. Nobody has reported that yet for this board. Would you like to tell the project, so that it can be marked as tested?|{0} 已写入并校验无误。还没有人报告过此编程器上的结果。是否告知项目，以便将其标记为已测试？
ReportFailed|Working on {0} failed. If the contacts are clean and the chip is good, its data in the list may be wrong. Would you like to tell the project?|对 {0} 的操作失败。如果接触良好且芯片正常，列表中的数据可能有误。是否告知项目？
ReportConsent|This program sends nothing. The button opens GitHub in your browser with this text filled in; it is only published when you submit it there, under your GitHub name, for everyone to see. You can change the text first. It holds no chip contents, no file names and no serial numbers.|本程序不会发送任何内容。点击按钮会在浏览器中打开 GitHub 并填入此文本；只有您在那里提交后才会以您的 GitHub 用户名公开发布。您可以先修改文本。其中不包含芯片内容、文件名或序列号。
ReportConsentCopy|This program sends nothing. The text holds no chip contents, no file names and no serial numbers.|本程序不会发送任何内容。文本中不包含芯片内容、文件名或序列号。
ReportOpen|Open GitHub|打开 GitHub
ReportCopy|Copy|复制
ReportNever|Don't ask again|不再询问
ReportNo|Not now|暂不
LogReportCopied|The report was copied.|报告已复制。
AboutLicense|Free software under the GNU General Public License, version 3 or later. It comes without any warranty.|本软件是自由软件，采用 GNU 通用公共许可证第 3 版或更高版本，不提供任何担保。
SecDots|Security registers...|安全寄存器...
SecHint|Extra memory of {0}, apart from its normal contents. Devices may keep serial numbers or keys there. Erasing the chip doesn't erase it. This program never locks a register.|{0} 的附加存储区，独立于正常内容。设备可能在其中保存序列号或密钥。擦除芯片不会擦除它。本程序绝不会锁定寄存器。
SecItem|Register {0}, {1} bytes|寄存器 {0}，{1} 字节
SecItemLocked|locked|已锁定
SecItemBlank|blank|空白
SecChanged|{0} bytes to write|待写入 {0} 字节
SecAsk|Write security register {0} of {1}? Its old contents are saved in the backup folder first.|写入 {1} 的安全寄存器 {0}？旧内容会先保存到备份文件夹。
SecNone|{0} has no security registers that this program can use.|{0} 没有本程序可用的安全寄存器。
SecLocked|Register {0} is locked for ever. It can only be read.|寄存器 {0} 已永久锁定，只能读取。
SecTooBig|That is more than the {0} bytes of the register.|超过了寄存器的 {0} 字节。
SecVerify|Security register {0} differs from what was written, first at {1}h.|安全寄存器 {0} 与写入的数据不同，首个差异位于 {1}h。
SecOther|Writing security register {0} also changed register {1}. This chip has another layout; don't use this function with it.|写入安全寄存器 {0} 时寄存器 {1} 也发生了变化。此芯片布局不同，请勿对其使用此功能。
LogSecOk|Security register {0} written and verified.|安全寄存器 {0} 已写入并校验。
SpdDots|Memory module (SPD)...|内存条信息 (SPD)...
SpdNone|The buffer doesn't begin with the SPD of a memory module (SDR to DDR5).|缓冲区开头不是内存条 SPD（SDR 至 DDR5）。
SpdMaker|Manufacturer code|制造商代码
SpdPart|Part number|部件号
SpdSerial|Serial number|序列号
SpdDate|Year and week|年份和周
SpdHex|8 hex digits|8 位十六进制
SpdDateHint|YYWW, e.g. 2407|YYWW，例如 2407
SpdSumOk|The checksums are right.|校验和正确。
SpdSumBad|A checksum is wrong. Apply corrects it.|校验和错误。点击“应用”可修正。
SpdShort|The data ends before the part with manufacturer, part number and serial number.|数据在制造商、部件号和序列号部分之前结束。
SpdTimingNote|Smaller times make the memory faster and can keep the computer from starting. Keep the original file.|时间越小内存越快，但可能导致电脑无法启动。请保留原始文件。
SpdVoltageNote|This changes only the buffer. The SPD chips of DDR3 to DDR5 modules can't take the 5 V of the 24xx socket: read and write them only with a 3.3 V supply (DDR5: 1.8 V).|这只修改缓冲区。DDR3 至 DDR5 内存条的 SPD 芯片不能承受 24xx 插座的 5V：只能用 3.3V 电源读写（DDR5：1.8V）。
SpdMakerBad|The manufacturer code must have 4 hex digits, e.g. 80CE for Samsung.|制造商代码必须为 4 位十六进制，例如三星为 80CE。
SpdPartBad|The part number can have up to {0} plain letters, digits and signs.|部件号最多 {0} 个普通字母、数字和符号。
SpdSerialBad|The serial number must have 8 hex digits.|序列号必须为 8 位十六进制。
SpdDateBad|Give year and week with 4 digits, e.g. 2407. Weeks go from 01 to 53.|请用 4 位数字输入年份和周，例如 2407，周为 01 至 53。
SpdTimingBad|The time for {0} is not possible.|{0} 的时间无效。
LogSpdSet|The SPD in the buffer was changed, with right checksums. Undo takes it back.|缓冲区中的 SPD 已修改，校验和已修正。可以撤销。
LogRescue|The block at {0}h could not be written completely. What it held before is saved in {1}. To put it back: “Load a file at an address” with {0}, then “Write changed blocks only”.|地址 {0}h 处的块未能完整写入。原有内容已保存到 {1}。恢复方法：用“将文件载入指定地址”载入到 {0}，再执行“仅写入变化的块”。
LogIdleVoltage|Nothing was done for a while: the voltage is back at 1.8 V, which is safe for every chip.|空闲一段时间，电压已恢复为 1.8 V，对所有芯片都安全。
LogCh341|This board can't switch the voltage. It gives 3.3 V, and many CH341A boards even have 5 V on the data pins: measure before you trust it with a valuable chip. Never put a 1.8 V chip in without a 1.8 V adapter.|该编程器无法切换电压。供电为 3.3 V，而许多 CH341A 板的数据引脚甚至是 5 V：用于重要芯片前请先测量。没有 1.8 V 转接板时，切勿放入 1.8 V 芯片。
IdleVoltage|Back to 1.8 V when idle|空闲时恢复 1.8 V
VoltageOnly33|3.3 V (fixed)|3.3V（固定）
VoltageCh341Note|This board can't switch it. On many CH341A boards the data pins carry 5 V.|该编程器无法切换。许多 CH341A 板的数据引脚为 5 V。
VoltageAdapter|{0} is a 1.8 V chip. Only use it with a 1.8 V adapter.|{0} 是 1.8 V 芯片，只能配合 1.8 V 转接板使用。
VoltageAdapterAsk|{0} is a 1.8 V chip, but this board always gives 3.3 V or more. That destroys the chip. Is a 1.8 V adapter between the board and the chip?|{0} 是 1.8 V 芯片，但该编程器始终输出 3.3 V 或更高电压，会损坏芯片。编程器与芯片之间是否接有 1.8 V 转接板？
VoltageMax36Measure|{0} is rated for 3.6 V at most, and many CH341A boards have 5 V on the data pins. Continue only if you measured 3.3 V there. Continue?|{0} 最高额定电压为 3.6 V，而许多 CH341A 板的数据引脚为 5 V。只有测得为 3.3 V 时才可继续。继续？
SpeedCh341|About 1.5 MHz, fixed on this board|约 1.5 MHz，该编程器固定
WriteAsk|Write {0} to {1}, from address {2}h.|将 {0} 写入 {1}，起始地址 {2}h。
WriteErase|Erase the whole chip first|先擦除整片芯片
WriteEraseOn|Everything the chip holds now will be lost, also outside the part that is written.|芯片中现有的全部数据都会丢失，包括写入范围以外的部分。
WriteEraseOff|Only works where the chip is blank. That is checked before anything is written.|仅适用于芯片为空的区域，写入前会先检查。
WriteNoErase|This type needs no erase. Only the bytes at these addresses change.|该类型无需擦除，只会改变这些地址的数据。
WriteVerify|Verify afterwards|写入后校验
FindPrevious|Find previous|查找上一个
FindAll|Find all|查找全部
AsText16|Text, 2 bytes per character (UTF-16)|双字节文本（UTF-16）
IgnoreCase|Ignore upper and lower case|忽略大小写
BadText|Enter a text without special characters.|请输入不含特殊字符的文本。
FoundMany|Found: {0}. Click one to go there.|找到 {0} 处，点击可跳转。
FoundLimit|The first {0} are shown. Click one to go there.|显示前 {0} 处，点击可跳转。
BookmarkDots|Bookmark...|书签...
Bookmarks|Bookmarks|书签
BookmarkName|Name:|名称：
BookmarkRemove|Remove this bookmark|移除此书签
StatusDots|Protection and status...|保护与状态...
StatusHead|{0}. Only read, nothing was changed.|{0}。仅读取，未作任何更改。
StReg|{0} = {1}h ({2})|{0} = {1}h（{2}）
StNone|This type has no status register, so there are no lock bits to show.|该类型没有状态寄存器，因此没有可显示的锁定位。
StFree|Nothing is write-protected.|没有写保护。
StLocked|Write-protected: {0}h to {1}h ({2}).|写保护范围：{0}h 到 {1}h（{2}）。
StSomeLocked|A part of the chip, or all of it, is write-protected.|芯片的部分或全部有写保护。
StBlockLocks|Blocks can also be locked one by one in this mode. After power-up all of them are.|此模式下可逐块锁定，上电后所有块均为锁定状态。
StRegFree|The protection can be changed by command.|保护设置可用命令更改。
StWpPin|While the WP pin is low, the protection can't be changed.|WP 引脚为低电平时，无法更改保护设置。
StUntilPower|The protection is locked until the power is cut.|保护设置已锁定，直到断电。
StForEver|The protection is locked, with most makers for ever. The protected part can't be changed any more.|保护设置已锁定，多数厂商为永久锁定，受保护部分无法再更改。
StOtpLocked|Security register {0} is locked for ever. The normal memory is not affected.|安全寄存器 {0} 已永久锁定，不影响普通存储区。
StQuadOn|Quad mode is on: the WP and HOLD pins are data lines.|四线模式已开启：WP 和 HOLD 引脚用作数据线。
StQuadOff|Quad mode is off.|四线模式已关闭。
StNandLocked|Write-protected. That is normal for NAND after power-up and is lifted when writing.|有写保护。NAND 上电后正常如此，写入时会解除。
StEccOn|The chip's error correction is on.|芯片纠错功能已开启。
StEccOff|The chip's error correction is off.|芯片纠错功能已关闭。
StPage|The page size for this ID is {0} bytes.|此 ID 的页大小为 {0} 字节。
EnvDots|U-Boot settings...|U-Boot 环境变量...
EnvTitle|U-Boot settings|U-Boot 环境变量
EnvHint|One setting per line: name=value. The checksum is corrected for you. Only the buffer changes; write it to the chip afterwards.|每行一个设置：名称=值。校验和会自动修正。只更改缓冲区，之后需写入芯片。
EnvPlace|{0}h, {1}|{0}h，{1}
EnvInUse|in use|使用中
EnvOld|older copy|旧副本
EnvUsed|{0} of {1} bytes used|已用 {0}/{1} 字节
EnvNone|No U-Boot settings recognized in the buffer. They may be compressed or encrypted.|缓冲区中未识别到 U-Boot 设置，可能已压缩或加密。
EnvOdd|These settings can't be shown as text without loss, so they can't be edited here.|这些设置无法无损地显示为文本，因此无法在此编辑。
EnvBadLine|Line {0}: write name=value, with no spaces in the name.|第 {0} 行：请写成 名称=值，名称中不能有空格。
EnvBadChar|Line {0}: the character “{1}” can't be stored.|第 {0} 行：字符“{1}”无法存储。
EnvTwice|Line {0}: “{1}” is there twice.|第 {0} 行：“{1}”重复。
EnvTooLong|Too long by {0} bytes.|超出 {0} 字节。
LogEnvSet|U-Boot settings changed in the buffer, checksum corrected. To put them in the chip: “Write changed blocks only”.|已更改缓冲区中的 U-Boot 环境变量并修正校验和。写入芯片请用“仅写入变化的块”。
Boot|Boot loader|引导程序
BootNone|No known boot loader recognized.|未识别到已知的引导程序。
BootSaved|Settings at {0}h, {1} (checksum is right)|设置位于 {0}h，{1}（校验和正确）
BootBuiltIn|Settings built into U-Boot at {0}h, {1}. They are used as long as nothing else is saved.|U-Boot 内置设置，位于 {0}h，{1}。没有其他已保存的设置时使用。
BootApply|Apply|应用
BootDiscard|Discard|放弃
BootAsText|Edit as text...|以文本编辑...
BootChanged|Changed, not applied yet.|已更改，尚未应用。
BootApplyHint|Puts the changes in the buffer and corrects the checksums. Write the buffer to the chip afterwards.|将更改写入缓冲区并修正校验和。之后请将缓冲区写入芯片。
BootPendingAsk|The boot loader card has changes that aren't applied. They are not in the buffer. Continue without them?|引导程序卡片中有尚未应用的更改，缓冲区中没有这些更改。不使用它们并继续？
BootStale|The buffer has changed in the meantime. Look at the settings again and repeat the change.|缓冲区在此期间已改变。请重新查看设置并再次更改。
EspMode|Flash mode|闪存模式
EspSize|Flash size|闪存容量
EspFreq|Flash speed|闪存频率
EspSigned|This loader is signed (secure boot), so it can't be changed.|该引导程序已签名（安全启动），无法更改。
LogEspSet|ESP32 boot loader settings changed in the buffer, hash corrected. To put them in the chip: “Write changed blocks only”.|已更改缓冲区中的 ESP32 引导程序设置并修正哈希。写入芯片请用“仅写入变化的块”。
EnvBuiltInAsk|These settings are part of the U-Boot program itself. A mistake here can stop the device from starting, and then only a programmer like this one can repair it. Keep a backup of the whole chip.\n\nChange them in the buffer?|这些设置是 U-Boot 程序本身的一部分。出错可能导致设备无法启动，届时只能用编程器修复。请保留整片芯片的备份。\n\n在缓冲区中更改？
EnvBuiltInTag|built in|内置
FoundOnly|Not found anywhere else.|其他位置未找到。
HintFind|Search the buffer for bytes or text. Selected bytes are filled in.|在缓冲区中查找字节或文本，会自动填入选中的字节。
HintFindPrevious|Go to the match before this one.|跳转到上一个匹配处。
HintFindNext|Go to the next match.|跳转到下一个匹配处。
MapHint|Overview of the surrounding bytes. Blue: letters, green: digits and signs, purple: 01-1F, gray: 80-FE, light gray: 00, white: FF. Click to go there, drag to scroll.|周围字节的概览。蓝色：字母，绿色：数字和符号，紫色：01-1F，灰色：80-FE，浅灰：00，白色：FF。单击可跳转，拖动可滚动。
PrevBookmark|Previous bookmark|上一个书签
NextBookmark|Next bookmark|下一个书签
HintPrevBookmark|Go to the bookmark before this place.|跳转到此处之前的书签。
HintNextBookmark|Go to the bookmark after this place.|跳转到此处之后的书签。
BookmarkColor|Color:|颜色：
BookmarkEdit|Change this bookmark|更改此书签
Socket|Socket|插座
SocketChoose|Choose a type to see where the chip goes.|选择类型以查看芯片的放置位置。
Socket25|In the half away from the lever, notch towards the lever.|放在远离拉杆的一半，缺口朝向拉杆。
Socket24|In the half beside the lever, notch towards the lever. 5 V here!|放在靠近拉杆的一半，缺口朝向拉杆。此处为 5V！
SocketAdapter|Not straight into the socket: AT45 needs an adapter.|不可直接插入：AT45 需要转接器。
'''

# Taiwan wording first, then single characters.
WORDS = [('调试日志', '偵錯記錄'), ('芯片', '晶片'), ('文件夹', '資料夾'), ('文件', '檔案'), ('缓冲区', '緩衝區'), ('编程器', '燒錄器'), ('保存', '儲存'), ('打开', '開啟'),
         ('数据', '資料'), ('字节', '位元組'), ('程序', '程式'), ('源代码', '原始碼'), ('信息', '資訊'), ('校验', '驗證'), ('固件', '韌體'), ('默认', '預設'),
         ('查找', '尋找'), ('视图', '檢視'), ('重启', '重新啟動'), ('点击', '按一下'), ('取消', '取消'), ('文本', '文字'), ('退出', '結束'), ('编写', '撰寫')]

# One pair after the other: simplified, traditional.
PAIRS = '发發浏瀏钥鑰钮鈕缀綴绝絕证證从從导導独獨环環签簽约約绿綠缩縮详詳资資贴貼辑輯过過远遠适適闲閒频頻颜顏滚滾览覽双雙扩擴弃棄压壓厂廠装裝脚腳别別与與丢丟丝絲两兩个個临臨为為义義后後于於仅僅们們会會传傳余餘储儲关關内內写寫冲衝击擊切切则則动動参參变變叠疊号號启啟围圍图圖坏壞块塊处處备備复復头頭夹夾实實对對将將带帶并並应應开開异異当當录錄态態执執护護报報择擇损損换換据據数數断斷无無时時显顯权權构構机機查查标標样樣检檢没沒洁潔测測浅淺点點状狀现現电電码碼确確种種称稱红紅终終结結继繼绪緒续續缓緩编編范範规規视視触觸认認让讓许許设設识識试試该該误誤说說请請读讀败敗转轉载載较較输輸边邊还還这這进進连連选選递遞钟鐘销銷锁鎖错錯长長闭閉间間随隨颗顆项項页頁驱驅验驗骤驟响響杰傑单單类類记記语語拟擬区區纠糾线線荐薦询詢谢謝镜鏡闪閃问問须須额額恒恆组組帮幫属屬'


def to_tw(s, m):
    for a, b in WORDS:
        s = s.replace(a, b)
    return ''.join(m.get(c, c) for c in s)


def main(out):
    m = dict(zip(PAIRS[::2], PAIRS[1::2]))
    en, cn, tw = {}, {}, {}
    for line in T.strip().splitlines():
        k, e, c = line.split('|')
        assert k not in en, k
        assert {x for x in '01234' if '{%s}' % x in e} == {x for x in '01234' if '{%s}' % x in c}, k
        en[k], cn[k] = e.replace('\\n', '\n'), c.replace('\\n', '\n')
        tw[k] = to_tw(cn[k], m)
    pt = {}
    for line in open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'lang_pt-BR.txt'), encoding='utf-8').read().strip().splitlines():
        k, p = line.split('|')
        assert k in en and k not in pt, k
        assert {x for x in '01234' if '{%s}' % x in en[k]} == {x for x in '01234' if '{%s}' % x in p}, k
        pt[k] = p.replace('\\n', '\n')
    assert not en.keys() - pt.keys(), en.keys() - pt.keys()
    for name, d in (('en', en), ('zh-CN', cn), ('zh-TW', tw), ('pt-BR', pt)):
        with open(os.path.join(out, name + '.json'), 'w', encoding='utf-8') as f:
            json.dump(d, f, ensure_ascii=False, indent=1)
            f.write('\n')
    print(len(en), 'texts')
    left = {c for v in tw.values() for c in v if '\u4e00' <= c <= '\u9fff' and c not in m.values()}
    sys.stdout.reconfigure(encoding='utf-8')
    print('unchanged:', ''.join(sorted(left)))


if __name__ == '__main__':
    main(sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'src', 'Ch347.Core', 'Lang'))
