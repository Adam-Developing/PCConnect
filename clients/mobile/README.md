# PCConnect Mobile (Android & iOS)

Single shared **Kotlin Multiplatform + Compose Multiplatform** mobile client powering **both Android and iOS** from one codebase. Every screen, icon, colour, animation, ViewModel, API client, SignalR realtime client, and offline outbox is shared verbatim in `app/src/commonMain/`.

## Layout

- `app/src/commonMain/` — **Shared UI & Logic** (100% of screens, theme, vector drawables, `AppViewModel`, `PcConnectApi` over Ktor, SignalR JSON Hub Protocol over Ktor WebSockets, `ReminderOfflineStore`, `TokenStore`, pure-Kotlin PBKDF2 `PasswordVerifier`)
- `app/src/commonTest/` — Shared unit test suite (`PolicyAndContractTests`) running on both JVM and iOS Simulator
- `app/src/androidMain/` — Thin Android host (`MainActivity`, `PcConnectApplication`, Android Keystore AES-256-GCM storage, `BiometricPrompt`, Share Sheet, OkHttp Ktor engine)
- `app/src/iosMain/` — Thin Kotlin/Native bridge (`MainViewController`, `IosPlatformBridge`, Darwin Ktor engine, `NSRecursiveLock`, Compose iOS `BackHandler`)
- `iosApp/` — Thin Xcode host embedding `ComposeApp.framework` with native Keychain, CryptoKit AES-256-GCM offline cache, `LocalAuthentication` Face ID / Touch ID, and `UIActivityViewController`

## Running on Android

From the repository root on Windows:

```cmd
make mobile
```

Or directly via Gradle:

```bash
cd clients/mobile
./gradlew assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

## Running on iOS (macOS + Xcode 15/16+)

1. Ensure a JDK 17+ is installed (Xcode's build phase runs `./gradlew :app:embedAndSignAppleFrameworkForXcode`).
2. Open `clients/mobile/iosApp/iosApp.xcodeproj` in Xcode.
3. Select the `iosApp` scheme and an iPhone or iPad simulator (iOS 16+), then press **Run** (`Cmd+R`).
4. For a physical device, select the `iosApp` target → **Signing & Capabilities** and choose your Apple Developer Team.

## Running Unit Tests

```bash
cd clients/mobile
./gradlew :app:testDebugUnitTest :app:lintDebug   # Android + shared tests
./gradlew :app:iosSimulatorArm64Test              # iOS Simulator tests (macOS)
```
