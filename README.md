# SCUF Nemesis Pro Push-to-Talk

**Z Push to Talk** is a small Windows app made for the **SCUF Nemesis Pro** controller. It turns the controller's Z button into a push-to-talk button.

**[Download the app (.exe)](https://github.com/ronk2002/scuf-nemesis-pro-push-to-talk/raw/main/Z-Push-to-Talk.exe)**

The controller's own software can only map Z to other controller buttons. This app reads the Z button directly, so you can use it for something else while you hold it.

![The app window while Z is held](screenshot.png)

## What it does

While you hold Z on the controller, the app does one of these:

- **Turn my microphone on:** the microphone you choose stays muted in Windows until you hold Z on the controller.
- **Press a keyboard key:** the app holds down a key of your choice until you let go.
- **Nothing:** turns the function off without closing the app.

## Requirements

- Windows 10 or 11, 64-bit
- SCUF Nemesis Pro controller

Tested with a USB cable. Wireless support is included but has not been tested.

## Install

1. Download [Z-Push-to-Talk.exe](https://github.com/ronk2002/scuf-nemesis-pro-push-to-talk/raw/main/Z-Push-to-Talk.exe). There is nothing to install.
2. Move it to a normal folder, such as one in Documents. Don't use Program Files, because the app saves its settings next to itself.
3. Double-click it to open it.

If your browser blocks the .exe, download the [zip version](https://github.com/ronk2002/scuf-nemesis-pro-push-to-talk/raw/main/Z-Push-to-Talk.zip) instead, then right-click it and choose **Extract All**.

Windows may show a "Windows protected your PC" message because the app isn't code-signed. If you're comfortable running it, choose **More info**, then **Run anyway**. You can also build it yourself from the source code (see below).

## How to use it

1. **Make sure the Z button isn't assigned to anything in the SCUF Nemesis Pro Companion App.** Click the Z button there and choose **Disabled**. Otherwise, holding Z also presses whatever button it's assigned to.
2. Connect the controller and open Z Push to Talk. The top line should say **Controller connected**.
3. Hold Z on the controller. The bar turns cyan (bright blue) when the app sees the button.
4. Under **Choose what the Z button does**, pick an option:
   - **Turn my microphone on while I hold Z:** pick your microphone from the list. Set your voice chat app to open mic or voice activity, using that same microphone.
   - **Press a keyboard key while I hold Z:** click the key button, then press the key you want. Set that key as push-to-talk in your voice chat app.

### Running in the background

Click **Run in the background** or close the window, and the app keeps working. Look for the round Z icon near the clock, or under the **^** arrow.

- **Open the window again:** click the icon.
- **Quit completely:** click **Quit** in the window, or right-click the icon and choose **Quit**.

The app doesn't start with Windows.

## Good to know

- In microphone mode, you are muted in every app until you hold Z on the controller. Quitting the app unmutes the microphone.
- If the app crashes and your microphone stays muted, open the app again and click **Quit**.
- If your microphone isn't in the list, connect it and restart the app.
- Keyboard mode works in whichever window is active, so holding Z on the controller while you are in a text box types the key.
- Some programs restrict input-mapping software. Check the rules of the software you use before using keyboard mode.
- The app makes no internet connections and doesn't change your controller's profiles. It saves its settings in `settings.txt`, next to the app.
- A future controller firmware update could stop the app from reading the Z button.

## Build it yourself

Download the source code, then run this in PowerShell from its folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

It uses the C# compiler included with Windows, so there is nothing else to install.

## Disclaimer

This is an unofficial project. It is not made, endorsed or supported by SCUF Gaming or Corsair. Product names belong to their owners. Use it at your own risk.

## License

[MIT](LICENSE)
