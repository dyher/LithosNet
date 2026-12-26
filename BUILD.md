# Building NeolithSharp (cross-platform)

One driver core, three hosts:

| Project | What |
|---|---|
| `src/NeolithSharp/NeolithSharp.Core.csproj` | Driver core library (net8.0). The legacy csc build compiles this directory directly as an exe including `Driver/Entry.cs`. |
| `src/NeolithSharp.Host/` | Console host → `neolith-sharp` / `neolith-sharp.exe` for linux-x64, linux-arm64, win-x64, win-arm64. |
| `src/NeolithSharp.Android/` | Android host (net8.0-android): foreground service runs the driver natively — no Termux. Mudlib ships inside the APK and is extracted to the app data directory on first launch. |

## One-click packaging

```bash
tools/build_all.sh                # 4 desktop packages + 2 APKs into dist/pkg/
tools/build_all.sh --skip-android # desktop only
pwsh tools/build_all.ps1          # Windows wrapper
```

Requirements: .NET SDK 8.0; for Android also the `android` workload
(`dotnet workload install android`), JDK 17, and an Android SDK with
platform 34 + build-tools 34.0.0. The script looks for the SDK/JDK in
`~/workspace/.tools/{dotnet-sdk,android-sdk,jdk17}` by default; override
with `DOTNET=`, `ANDROID_SDK_DIR=`, `JAVA_HOME=`.

Desktop packages are self-contained single-file publishes (runtime
bundled, ~70 MB binary) with the `mudlib/` tree beside the binary.
Native SQLite (`e_sqlite3`, via SQLitePCLRaw) is bundled and extracted
at startup, so the `db_*` efuns need no system libsqlite3/winsqlite3;
the resolver falls back to system libraries for bare csc builds.
On Linux, ICU (`libicu`, present on most distros) is required by the
.NET runtime's globalization support.

## Running

Desktop/server (from the unpacked package directory):

```bash
./neolith-sharp -f mudlib/config.mmorpg   # MMORPG: login 16900 / char 16121 / map 15121
./neolith-sharp --test tests                     # self tests (from repo root)
./neolith-sharp                                  # demo mudlib, telnet :4000
```

Windows: same with `neolith-sharp.exe`. Allow the ports through the
firewall for LAN clients.

Android: install the APK for your CPU (`android-arm64` for almost all
phones, `android-x64` for emulators/Chromebooks), open the app, tap
「啟動伺服器」(Start server). The driver runs in a foreground service
(notification shown) and keeps running with the screen off. The
bundled mudlib is extracted to `Documents/NeolithSharp/mudlib` on
first start (falling back to app directories without storage
permission); account saves under `mudlib/data` survive mudlib updates
and app restarts. Connect a client to the phone's LAN IP on ports
16900/16121/15121. To run another mudlib, pick its folder in the app
and select its config (root `config.*` or `adm/etc/config.*`, or type
a relative path); the choice persists and a missing config aborts
loudly instead of falling back. See `docs/GUI與Android開服.md`.
The APK is debug-signed (installable directly; re-sign with your own
keystore for distribution).

## Notes / honest limits

- Device status (2026-12-23): the APK was installed and launched on a
  real Xiaomi phone; mudlib extraction worked, but the driver then
  died on `Console.CancelKeyPress` (unsupported on Android). That is
  fixed (guarded; the app Stop button uses `RequestShutdown()`), plus
  `rusage`/`query_host_name` platform guards from the same audit.
  The fixed APK still awaits a second on-device run to confirm the
  server stays up and accepts clients.

- Android system `libsqlite.so` is not app-accessible, hence the
  bundled `e_sqlite3`. FFI efuns can only load libraries the app may
  dlopen (bundled/system public libraries).
- No trimming/AOT: the LPC runtime uses reflection-shaped dispatch.
  APK/binary size is the trade-off.
- Multi-process map sharding: run several desktop binaries with the
  node topology env vars (see MMORPG.md); on Android the single
  process runs login+char+map together.
