# Third-party notices

## Gumko/airpods-native-win (MIT)

The design, safety model and protocol logic of the HCI proxy in `hci/` (watchdog, service host,
pipe server, USB/IP server, WinUSB host, L2CAP man-in-the-middle, driver switching and emergency
restore) are ported to C# from https://github.com/Gumko/airpods-native-win.

```
MIT License

Copyright (c) 2026 AirPods Native for Windows Contributors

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
```

## Used at run time, not included

- **usbip-win2** by Vadym Hrynchyshyn (https://github.com/vadimgrn/usbip-win2): the signed USB/IP
  client the proxy relies on. Installed separately (`winget install --id vadimgrn.usbip-win2`).
- Microsoft's inbox `winusb.inf` / WinUSB.

## Protocol references (no code used)

These projects documented the AirPods' Bluetooth messages through their own reverse engineering.
PodPC implements the same wire formats in its own code; no source code was copied from them.

- LibrePods: https://github.com/librepods-org/librepods (GPL-3.0)
- AirPodsDesktop: https://github.com/SpriteOvO/AirPodsDesktop (GPL-3.0)
- WPods: https://github.com/FPNDev/wpods (GPL-3.0)

FFmpeg (https://ffmpeg.org) isn't part of PodPC and isn't distributed with it. If it's installed on the PC, PodPC runs it as a
separate program to decode the AirPods' microphone.
- MagicPods for Windows: https://github.com/steam3d/MagicPods-Windows
- ToothTray: https://github.com/m2jean/ToothTray (BSD-2-Clause)
- easy-handoff: https://github.com/tattsun/easy-handoff (MIT)

AirPods, iPhone and Mac are trademarks of Apple Inc. PodPC is an independent project and is not
affiliated with, endorsed or sponsored by Apple.
