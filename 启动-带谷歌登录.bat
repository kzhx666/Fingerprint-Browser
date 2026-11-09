@echo off
chcp 936 >nul
set GOOGLE_API_KEY=<REDACTED-CHROMIUM-PUBLIC-API-KEY>
set GOOGLE_DEFAULT_CLIENT_ID=<REDACTED-CHROMIUM-PUBLIC-CLIENT-ID>
set GOOGLE_DEFAULT_CLIENT_SECRET=<REDACTED-CHROMIUM-PUBLIC-CLIENT-SECRET>
start "" "D:\KZBuild\App\chrome.exe" --user-data-dir="D:\KZProfiles\Ö÷¿Ø1\Data" --profile-name=Ö÷¿Ø1 --fingerprint=66367 --fingerprint-platform=windows --timezone=Asia/Shanghai --bookmark-bar-rows=1 --disable-features=DiceHeaderVersion2 --no-first-run --no-default-browser-check
