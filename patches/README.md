# Moonlight desktop fill

`moonlight-fill.patch` applies to Moonlight Qt v6.2.0, commit
`de2467e433821664cdd2224aad8c89a625be1ad9`.

CustomRemote sets `MOONLIGHT_STRETCH=1` only for Free mouse sessions. The
patch keeps the full destination rectangle in Moonlight's shared video/input
scaling helper. This stretches the whole picture without cropping and keeps
absolute mouse and touch coordinates aligned. Without the variable, or with
`MOONLIGHT_STRETCH=0`, Moonlight retains its original aspect-ratio behavior.

CustomRemote also requests the selected physical display's native resolution
in Automatic picture size mode. Otherwise Sunshine may insert black padding
inside the encoded video, which a client-side stretch cannot remove.

## Rebuilding the bundled Windows viewer

Build prerequisites used here: Visual Studio 2022 C++ Build Tools 14.42,
Qt 6.10.3 MSVC 2022 x64 (base, declarative, tools, SVG, shader tools), and jom.
The normal upstream build instructions also apply.

1. Clone `https://github.com/moonlight-stream/moonlight-qt.git` at v6.2.0,
   including recursive submodules.
2. Apply this patch with `git apply <path-to-moonlight-fill.patch>`.
3. Extract `windows-x64.zip` from the `v19` release of
   `https://github.com/moonlight-stream/moonlight-qt-deps` into `libs/windows`.
4. From an x64 VS developer prompt with Qt's `bin` directory on PATH, run
   `qmake moonlight-qt.pro`, then `jom -j 8 release`.
5. Stage `app/release/Moonlight.exe`, `AntiHooking/release/AntiHooking.dll`,
   the DLLs from `libs/windows/lib/x64`, and `app/SDL_GameControllerDB/gamecontrollerdb.txt`.
6. Deploy matching Qt libraries into that staging directory with
   `windeployqt --release --qmldir app/gui --no-opengl-sw --no-compiler-runtime --no-sql --no-ffmpeg --dir <stage> <stage>/Moonlight.exe`.
   Include the MSVC runtime DLLs, `portable.dat`, and the existing portable
   `Moonlight Game Streaming Project` settings directory.
7. Close the viewer before replacing its `moonlight` directory. Preserve the
   old directory as a backup. Rebuild CustomRemote with `build.cmd` and reconnect.

Keep the source patch when updating Moonlight; replacing only the executable
with an upstream release removes desktop fill support.
