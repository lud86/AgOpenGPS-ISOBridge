# isoshim

The engine of the terminal built into AgOpenGPS: a small C library over AgIsoStack++ (terminal server, drawing of the
implement's screens, auxiliary control AUX-N). AgOpenGPS calls it from `AgLibrary/VirtualTerminal/TerminalEngine.cs`; the CAN
frames come and go through the ISOBridge, so the library opens no port and no adapter.

It is a copy of the native library of [SharpIsoTerm](https://github.com/chriskinal/SharpIsoTerm) at commit 24cf036 (MIT, see
`LICENSE`), with AUX-N added.

GitHub builds `isoshim.dll` with each version. To build it by hand (Visual Studio 2022, CMake, Git):

```
cmake -S . -B build -A x64
cmake --build build --config Release --target isoshim
```

Then put `build/Release/isoshim.dll` beside `AgOpenGPS.exe`. Without it AgOpenGPS runs as before, but for the terminal.
