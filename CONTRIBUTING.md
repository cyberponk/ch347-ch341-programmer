# Helping

**Reporting a chip** is the most useful thing: only a few of the 1700 types have been tried on real hardware. In the program: *Tools > Report this chip*.
It shows the text, and opens GitHub with it; you send it there yourself. Failures are as useful as successes.

**Taking a report into the list:** add a line to `src/Ch347.Core/Chips/tested.csv` (type, manufacturer and name exactly as in `chips.csv`), with the issue number as source, e.g. `#12`.
`read` if only reading was tried, `write` if something was written and compared. A test checks that the chip exists.

**Correcting or adding a chip:** `src/Ch347.Core/Chips/chips.csv`. Please link the maker's data sheet in the pull request, above all for the voltage: 3.3 V destroys a 1.8 V chip.

**Code:** the .NET 10 SDK, then `dotnet test tests/Ch347.Tests` and `dotnet test tests/Ch347.App.Tests`. They need no board and never touch one.
Texts are in `tools/make_lang.py` (English and Chinese) and `tools/lang_pt-BR.txt`; `python3 tools/make_lang.py` makes the files the program uses.

Never put chip contents, firmware or files of other programs into an issue or a pull request.

What you contribute is under the licence of the project, GPL-3.0-or-later.
