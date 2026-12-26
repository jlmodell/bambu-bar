Bambu Bar with **Snapmaker U1** and **Anycubic Kobra X** support, for Windows and macOS. This is an unofficial build of a fork of [Bambu Bar](https://github.com/rolottr/bambu-bar), not supported by its authors.

**Which file**
- Windows 10 or 11 on most PCs: the `x64` `.exe`
- Windows on ARM: the `arm64` `.exe`
- macOS 26 or later: the `macos.zip`

The builds aren't signed. On Windows, SmartScreen may warn: choose **More info → Run anyway**. On a Mac, allow the app under **System Settings → Privacy & Security** after the first try.

**Adding the printers**
- **Snapmaker U1:** on the setup page open **Add a Snapmaker U1** and type its IP address.
- **Anycubic Kobra X:** no LAN mode. Sign in to Anycubic Slicer Next, quit it and open it once more. Then open **Add an Anycubic Kobra X** and get the login token with the button there.

Both were tested against simulated printers only, not real ones yet. The [README](https://github.com/jlmodell/bambu-bar#snapmaker-u1-macos-and-windows) has the details and limits.

The Windows installer includes parts of Rainmeter (GPL-2.0); its source is the Rainmeter `.zip` below. FFmpeg (LGPL) and its source offer are in the app's `ffmpeg` folder.
