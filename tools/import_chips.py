#!/usr/bin/env python3
"""Adds chips to src/Ch347.Core/Chips/chips.csv from the two open-source projects in ../opensource_alternatives, and corrects voltages.
Only facts are taken (name, ID, sizes, supply voltage). Can be run again: chips already in the list are left alone.
Sources: AsProgrammer chiplist.xml (MIT), IMSProg IMSProg.Dat (GPL-3 project), geometry of NAND chips checked against Linux drivers/mtd/nand/spi."""
import csv, os, re, struct

HERE = os.path.dirname(os.path.abspath(__file__))
CSV = os.path.join(HERE, '..', 'src', 'Ch347.Core', 'Chips', 'chips.csv')
OPEN = os.path.join(HERE, '..', '..', 'opensource_alternatives')
T25, T24, T95, TNAND, T45 = '25 FLASH', '24 EEPROM', '25/95 EEPROM', 'SPI NAND', '45 FLASH'
NEEDS5V, MAX3V6 = 64, 128

head, *rows = list(csv.reader(open(CSV, encoding='utf-8')))
# One spelling per manufacturer (the list had BOYA and Boya side by side).
spelling = {}
for r in rows:
    r[1] = spelling.setdefault(r[1].upper(), r[1])
have = {(r[0], r[2].upper()) for r in rows}


def add(kind, manuf, name, cid, size, page, mv=3300, flags=0):
    if (kind, name.upper()) in have or size > 256 << 20:
        return
    have.add((kind, name.upper()))
    rows.append([kind, spelling.setdefault(manuf.upper(), manuf), name, cid.upper(), str(size), str(page), str(mv), str(flags), '0', '0'])


def imsprog():
    d = open(os.path.join(OPEN, 'IMSProg', 'IMSProg_programmer', 'database', 'IMSProg.Dat'), 'rb').read()
    for o in range(0, len(d) - 0x43, 0x44):
        r = d[o:o + 0x44]
        text = r[:0x30].split(b'\0')[0].decode('latin1')
        if not text:
            return
        _, manuf, name = text.split(',')
        size, page = struct.unpack('<IH', r[0x34:0x3A])
        yield r[0x3A], manuf.strip(), name.replace('(1.8V)', '').strip(), (r[0x32:0x33] + r[0x31:0x32] + r[0x30:0x31]).hex().upper(), size, page, r[0x3E], 1800 if r[0x43] == 1 else 3300


# ---- corrections ----
FIX = {
    'N25Q256A11': 1800,  # Micron 20BB19 = 1.7-2.0 V. The original list says 3.3 V, which would destroy it.
    'BY25Q32A': 1800,    # ID 6860xx is Boya's 1.8 V family
    'BY25Q40AW': 1800,   # IMSProg lists this ID as 1.8 V; 1.8 V can't do harm
}
for r in rows:
    if r[2] in FIX:
        r[6] = str(FIX[r[2]])
    # The 24xx socket always gives 5 V, but these are rated for 3.6 V.
    if r[0] == T24 and (re.match(r'FM24CL', r[2]) or r[2] in ('AT24C02D', 'AT34C04', 'S-34C04A', 'S-34C02B')):
        r[7] = str(int(r[7]) | MAX3V6)

# ---- 25/95 EEPROM and FRAM, AT45: AsProgrammer ----
SKIP = re.compile(r'M35080|X25F|M25[CW]16|ST25C16')  # other commands, or not an SPI EEPROM at all
FIVE = re.compile(r'25C\d+$|M95\d+$|X25\d+$|X50\d+$|FM25040$|FM25C160$|FM25640$')
manuf = ''
for line in open(os.path.join(OPEN, 'UsbAsp-flash', 'chiplist.xml'), encoding='utf-8'):
    if m := re.match(r'\s*<([\w.-]+)>\s*$', line):
        manuf = m[1]
    m = re.match(r'\s*<(\S+) (.*?)/>', line)
    if not m:
        continue
    a = dict(re.findall(r'(\w+)="([^"]*)"', m[2]))
    name = m[1].lstrip('_')
    if a.get('spicmd') == '95' and not SKIP.match(name):
        five = manuf in ('MICROCHIP', 'ST', 'ICMIC', 'XICOR', 'RAMTRON') and FIVE.match(name)
        add(T95, manuf.replace('CATALYST_CSI', 'CATALYST'), name, a.get('id', ''), int(a['size']), int(a['page']), flags=NEEDS5V if five else 0)

ims = list(imsprog())
for t, manuf, name, cid, size, page, a4, mv in ims:
    if t in (3, 4) and 'F' not in name[4:] and not name.startswith('MB85RD') and page:
        name = name.replace('MS85RS1MLY', 'MB85RS1MLY')
        add(T95, manuf, name, '' if cid == '000000' else cid, size, page, mv)
    # DataFlash comes with 264/528-byte pages, or set (for good) to 256/512.
    if t == 5 and cid != '000000':
        add(T45, manuf, name, cid, size, page)
        add(T45, manuf, name + f' ({page // 33 * 32}-byte pages)', cid, size // 33 * 32, page // 33 * 32)
    if t == 5 and cid == '000000':
        add(T45, manuf, name + 'B', '', size, page)

# ---- SPI NAND. From 2 Gbit on, some need a plane or die bit; only those known to have one plane and one die are taken ----
ONE_PLANE = set('''A1D2 CD72 C8C2 C8D2 C842 C852 C882 C892 C22603 C26403 C2E403 C2A603 C2A201 EFAA22 EFBA22 0B32 0B35 0B52 E5B2'''.split())
for t, manuf, name, cid, size, page, a4, mv in ims:
    if t == 6 and page == 2048:
        if cid[4:] == cid[:2]:
            cid = cid[:4]   # the ID simply starts again
        if size <= 128 << 20 or cid in ONE_PLANE:
            add(TNAND, manuf, name, cid, size, page, mv)
for name, cid, mb, mv in (('TC58CVG0S3HRAIG', '98C2', 128, 3300), ('TC58CVG1S3HRAIG', '98CB', 256, 3300), ('TC58CYG0S3HRAIG', '98B2', 128, 1800),
                          ('TC58CYG1S3HRAIG', '98BB', 256, 1800), ('TC58CVG0S3HRAIJ', '98E2', 128, 3300), ('TC58CVG1S3HRAIJ', '98EB', 256, 3300),
                          ('TC58CYG0S3HRAIJ', '98D2', 128, 1800), ('TC58CYG1S3HRAIJ', '98DB', 256, 1800)):
    add(TNAND, 'KIOXIA', name, cid, mb << 20, 2048, mv)

# ---- more SPI NOR flash. SST types (BF) are left out: they need their own write or unlock commands ----
for t, manuf, name, cid, size, page, a4, mv in ims:
    if cid.startswith('EF50'):
        mv = 1800   # Winbond W25Q..BW, a 1.8 V family
    if t == 0 and cid != '000000' and not cid.startswith('BF') and page in (256, 512) and 1024 <= size:
        add(T25, manuf, name, cid, size, page, mv, 32 | (0 if size <= 16 << 20 else 8 if a4 == 0x21 else 4))

rows.sort(key=lambda r: [T25, T24, T95, TNAND, T45].index(r[0]))
with open(CSV, 'w', encoding='utf-8', newline='') as f:
    csv.writer(f, lineterminator='\n').writerows([head] + rows)
for k in (T25, T24, T95, TNAND, T45):
    print(k, sum(r[0] == k for r in rows))
