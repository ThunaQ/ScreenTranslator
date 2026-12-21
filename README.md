# ScreenTranslator

A lightweight Windows tool that translates text you cannot copy. Draw a box around any text on your screen, translate live video subtitles, or open a tiny dictionary box with one shortcut. No copy-pasting, no switching windows.

It is built for places where text is not selectable: games, embedded interfaces, images, videos, and anything drawn outside a normal text field.

## Screenshots

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/images/capture.png" alt="Screen capture translation">
      <br><b>Capture translation.</b> Drag a box around any text and the translation appears next to it.
    </td>
    <td width="50%" valign="top">
      <img src="docs/images/quick-translate.png" alt="Quick translate box">
      <br><b>Quick translate.</b> Type a word for its meanings or a sentence for its translation.
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="docs/images/subtitles.png" alt="Live subtitle translation">
      <br><b>Live subtitles.</b> The translation sits above the original subtitle while you watch.
    </td>
  </tr>
  <tr>
    <td colspan="2" align="center">
      <img src="docs/images/settings.png" alt="Settings window" width="420">
      <br><b>Settings.</b> Three tabs, instant interface language, configurable shortcuts.
    </td>
  </tr>
</table>

## What it does

### Translate any area of the screen

Press the capture shortcut (default `Ctrl+Alt+X`), drag a box around the text and release. The translation appears right next to your selection, with a copy button.

- Works in any application, on any monitor.
- The screen is frozen the moment you press the shortcut, so the capture is always a clean picture of what you were looking at.
- The text is read by the Tesseract OCR engine, with image enlargement, automatic light/dark detection, contrast correction and several fallback passes. Low-confidence words are dropped instead of being translated as nonsense.
- A message explains what went wrong when nothing could be read or translated.

### Translate video subtitles live

Turn on subtitle translation (default `Ctrl+Alt+S`, or from the tray menu) and the translation is shown right above the original subtitle while you watch.

- You place a resizable frame over the spot where subtitles appear. Only the text inside the frame is read.
- The translation sits above the original, so one-line and two-line subtitles never overlap their translation. Or choose to cover the original with the translation instead.
- Subtitle language, target language and text size are set separately from screenshot translation.
- Reading and translating run side by side, repeated lines are cached, and unreliable reads are checked twice before they are shown.
- The translation window is click-through. By default it is hidden from screenshots and recordings, so the app never reads its own output. An option in Settings shows it in screenshots and recordings too (when the translation is shown above the original).

### Quick translate box

Press `Ctrl+Alt+D` for a small floating box.

- Type a single word and see its translation plus other meanings grouped by word type, with a definition and an example when available.
- Type a sentence and get its translation as you type. Enter translates immediately.
- Pick the source (or "detect language") and target language at the top, swap them with one click, drag the box by its top bar, close it with the cross, Esc or the shortcut.

### Everything else

- **7 languages** for translation and for the interface: English, Turkish, Russian, Spanish, French, Italian and German. Switching the interface language applies instantly.
- **Two translation engines**: Google Translate for speed, Yandex Translate as an alternative. If one cannot be reached, the other is tried automatically.
- **History**: the last 20 screenshot translations, with a copy button for each.
- **Configurable shortcuts**: click a box in Settings and press the keys you want. A shortcut already used by another app is rejected.
- **Runs quietly** from the system tray and starts with Windows (on by default, can be turned off).
- **Single instance**: starting the app again opens Settings in the running copy instead of starting a second one.

## Getting started

**Installer (recommended)**

1. Open the **Releases** section of this repository.
2. Download the latest `ScreenTranslator_Setup_X.X.exe`.
3. Run it and follow the wizard. It adds a Start Menu shortcut, an optional desktop shortcut, and can be removed cleanly with "Uninstall ScreenTranslator".

**Portable (no install)**

1. Download the latest `ScreenTranslator_vX.X.zip` from Releases.
2. Extract it and run `ScreenTranslator.exe`.

On first launch the Settings window opens by itself. Choose your languages and shortcuts, then press the capture shortcut, drag a box around some text and release.

## Settings

Open Settings from the tray icon. It has three tabs.

| Tab | What you can change |
| --- | --- |
| General | Interface language, translation engine, source and target language (or auto-detect), capture shortcut, start with Windows |
| Subtitles | Subtitle language and target language, subtitle area, how the translation is shown, text size, show the translation in screenshots and recordings, subtitle shortcut |
| Quick translate | Shortcut, keep the box on top of other windows, show meanings for single words |

Default shortcuts: capture `Ctrl+Alt+X`, subtitles `Ctrl+Alt+S`, quick translate `Ctrl+Alt+D`. On some keyboard layouts `Ctrl+Alt+letter` collides with AltGr characters. If a character stops being typed, change the shortcut in Settings.

## Privacy

- Screenshots and subtitle images are processed on your computer. The OCR engine runs locally.
- The recognised text is sent to the selected translation service (Google or Yandex) to be translated, so an internet connection is required. Words typed into the quick translate box are sent the same way.
- Nothing is uploaded anywhere else. Settings are stored in `%AppData%\ScreenTranslator\settings.json`, and a small diagnostic log is kept in `%AppData%\ScreenTranslator\log.txt`.

## Building from source

Requirements: Windows 10 or 11, the .NET 8 SDK, and Visual Studio 2022 or later (or the `dotnet` CLI).

1. Clone the repository.
2. Make sure the `tessdata` folder next to the project contains the language files you need: `eng`, `tur`, `rus`, `spa`, `fra`, `ita`, `deu` (each as `<name>.traineddata`). The fast models from the [tessdata_fast](https://github.com/tesseract-ocr/tessdata_fast) repository are recommended. The project copies this folder to the output directory on build.
3. Build and run:

```
dotnet build
dotnet run --project ScreenTranslator
```

Run the tests with `dotnet test`.

### Project layout

```
ScreenTranslator/
  Core/        settings, localization, native Windows helpers, logging, single-instance guard
  Models/      data classes (translation history)
  Services/    OCR + translation, subtitle translation, dictionary lookup
  Views/       windows: screen capture, settings, history, quick translate, subtitle area editor
  Controls/    reusable UI: shortcut recorder, result popup, subtitle overlay
  Resources/   shared theme, application icon
  tessdata/    OCR language data
```

Adding an interface language means adding one entry to `Loc.Languages` and one dictionary to `Core/Localization.cs`.

## Tech stack

- C# and WPF on .NET 8
- [Tesseract](https://github.com/tesseract-ocr/tesseract) OCR, through the Tesseract .NET wrapper
- [GTranslate](https://github.com/d4n3436/GTranslate) for Google and Yandex translation
- xUnit for the unit tests
- GitHub Actions for build, packaging and releases

## Known limitations

- Subtitle translation reads bright subtitles (white or yellow text, the most common kind). Dark or very low-contrast subtitles may not be recognised, and very bright scenes can hide a subtitle for a moment.
- Subtitle translation needs Windows 10 version 2004 or later. The translation window may not appear over games or players running in exclusive fullscreen mode. Borderless and windowed modes work.
- Translating over the network adds a short delay to every new subtitle line. Offline translation is not available yet.
- The word meanings in the quick translate box come from a public Google Translate web endpoint. It needs no key, but it is not an official API and may change.
- The free translation services are rate limited. Very rapid, repeated requests can briefly fail.
- Multi-monitor setups with mixed DPI scaling are supported but not extensively tested. Feedback is welcome.
- Very low-contrast text on a busy, colourful background may occasionally be missed.

## Contributing

Issues and pull requests are welcome. If OCR misreads a certain kind of text, an issue with a screenshot helps a lot. For subtitle problems, mention the player and the subtitle colour, and attach `%AppData%\ScreenTranslator\log.txt` if you can.

## Credits

The application icon was created for this project. Tesseract and its language data, GTranslate and the other dependencies belong to their respective authors and are used under their own licenses, so please check each project for its terms.