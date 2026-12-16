# QR Drop

Send files and copied text between an Android phone and a Windows laptop by scanning a QR code. It works over your own Wi-Fi or hotspot.

**[Download for Windows and Android](https://github.com/sambhav2405/qr-drop/releases/latest)**

## Features
- Scan the laptop's QR once, then send files or text
- Ctrl+Alt+Q shows the QR from anywhere
- Encrypted transfer; only a phone that scanned the QR can send
- One setup file for the laptop, with the phone app inside

## Under the hood
- Transfers across different networks go through an AES-256-GCM encrypted relay
- Quick reconnect on the same Wi-Fi uses an HMAC challenge
- Unit tests check that tampered data is rejected

## Built with
Windows app: C#, WPF, .NET 8. Phone app: Kotlin.

## Build
1. Build the phone app: `gradle assembleRelease` in `android/` (needs the Android SDK).
2. Build the laptop app: `dotnet publish laptop -c Release -r win-x64 --self-contained -p:PublishSingleFile=true`, then rename the exe to `QRDrop-Setup.exe`.

The setup file is not code-signed, so Windows may show a SmartScreen warning.
This is a personal project; it has not had an outside security review.
