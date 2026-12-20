# Third-Party Open Source Software & Protocol Notices

Kerkenez Connect is licensed under the **MIT License** (see [LICENSE](LICENSE)). It is built in pure .NET 10 with zero third-party NuGet dependencies and zero GPL-licensed code or assets.

---

## 1. Runtime & Framework Components

### .NET 10 / Windows Desktop Runtime
- **Project**: .NET Runtime & Windows Forms (Microsoft / .NET Foundation and Contributors)
- **Repository**: https://github.com/dotnet/runtime
- **License**: MIT License

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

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

---

## 2. Protocol Interoperability & Trademark Disclaimers

Kerkenez Connect is an independent, clean-room implementation designed for local network interoperability. It is not affiliated with, endorsed by, or sponsored by any of the organizations or trademark holders listed below.

- **KDE Connect Protocol v8**: Interoperable with KDE Connect clients on Android and desktop platforms. "KDE" and "KDE Connect" are trademarks of KDE e.V.
- **LocalSend Protocol v2.1**: Clean-room interoperability with the MIT-licensed [`localsend/protocol`](https://github.com/localsend/protocol) specification.
- **Google Quick Share / Nearby Connections & UKEY2**: Clean-room interoperability with the Apache-2.0 [`google/nearby`](https://github.com/google/nearby) and [`google/ukey2`](https://github.com/google/ukey2) specifications. "Quick Share" and "Android" are trademarks of Google LLC.
- **Samsung Electronics**: "Samsung", "Galaxy Tab", and "S Pen" are trademarks of Samsung Electronics Co., Ltd.
- **Microsoft Windows APIs**: Second Display uses inbox Windows operating system APIs (DXGI Desktop Duplication, Direct3D 11 Video Processor, Media Foundation hardware encoders, and Win32 Synthetic Pointer Injection). "Microsoft" and "Windows" are trademarks of Microsoft Corporation.

---

## 3. Optional Second Display External Components

The optional Second Display feature downloads its driver and USB transport helpers on demand into `%LocalAppData%\Programs\Kerkenez\connect\VirtualDisplayDriver\` (never bundled into the core executable):

### VirtualDrivers / Virtual-Display-Driver (`MttVDD`)
- **Project**: Virtual Display Driver (`MttVDD`)
- **Repository**: https://github.com/VirtualDrivers/Virtual-Display-Driver
- **License**: MIT License

```
MIT License

Copyright (c) VirtualDrivers Contributors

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

### Google Android Platform Tools (`adb`)
- **Source**: Downloaded on demand from Google's official distribution (`https://dl.google.com/android/repository/`) when setting up USB Second Display.
- **License**: Android Software Development Kit License Agreement (https://developer.android.com/studio/terms).
- Not bundled in or redistributed by this repository.
