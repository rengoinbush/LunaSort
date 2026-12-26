# Third-party notices

## ECommons

A few small window helpers in `GameUi.cs` (firing addon callbacks, clicking the retainer talk bubble,
reading game text the way `GetText` does, and the gil shop window's values and buy callback from `AddonMaster.Shop`) are adapted from ECommons
(https://github.com/NightmareXIV/ECommons), used under the MIT License:

    MIT License
    
    Copyright (c) 2023 NightmareXIV
    
    Permission is hereby granted, free of charge, to any person obtaining a copy
    of this software and associated documentation files (the "Software"), to deal
    in the Software without restriction, including without limitation the rights
    to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
    copies of the Software, and to permit persons to whom the Software is
    furnished to do so, subject to the following conditions:
    
    The above copyright notice and this permission notice shall be included in all
    copies or substantial portions of the Software.
    
    THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
    IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
    FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
    AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
    LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
    OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
    SOFTWARE.
## Ideas, not code

- AutoRetainer (https://github.com/PunishXIV/AutoRetainer): its IPC names (busy state, protected items)
  are called at runtime; no code is copied.
- AetherLove (https://github.com/FFXIV-Aetherlove/Aetherlove): the market watch and sales log follow
  ideas from its market app; no code is copied.
- Market prices come from the public Universalis API (https://universalis.app).
