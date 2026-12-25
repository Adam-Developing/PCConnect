import ComposeApp
import CryptoKit
import Foundation
import LocalAuthentication
import Security
import UIKit

final class IosPlatformBridgeImpl: NSObject, IosPlatformBridge {
    private let keychainService = "com.adamkhattab.pcconnect.session"
    private let offlineKeyAccount = "offlineEncryptionKey"
    private let offlineFileName = "reminders_offline.enc"

    private var offlineFileURL: URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? FileManager.default.temporaryDirectory
        let dir = base.appendingPathComponent("PCConnect", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent(offlineFileName)
    }

    // MARK: - Keychain secrets

    func getSecret(key: String) -> String? {
        guard let data = readKeychainData(account: key) else { return nil }
        return String(data: data, encoding: .utf8)
    }

    func setSecret(key: String, value: String) {
        guard let data = value.data(using: .utf8) else { return }
        writeKeychainData(data, account: key)
    }

    func removeSecret(key: String) {
        deleteKeychainData(account: key)
    }

    // MARK: - CryptoKit AES-256-GCM offline cache

    func readOfflineCache() -> String? {
        let url = offlineFileURL
        guard FileManager.default.fileExists(atPath: url.path),
              let combined = try? Data(contentsOf: url)
        else {
            return nil
        }

        do {
            let key = readOrCreateOfflineKey()
            let box = try AES.GCM.SealedBox(combined: combined)
            let plaintext = try AES.GCM.open(box, using: key)
            return String(data: plaintext, encoding: .utf8)
        } catch {
            return nil
        }
    }

    func writeOfflineCache(payload: String) {
        guard let data = payload.data(using: .utf8) else { return }
        var url = offlineFileURL
        do {
            let key = readOrCreateOfflineKey()
            let sealed = try AES.GCM.seal(data, using: key)
            guard let combined = sealed.combined else { return }
            try combined.write(to: url, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
            var values = URLResourceValues()
            values.isExcludedFromBackup = true
            try? url.setResourceValues(values)
        } catch {
            // Silently ignore write failures; caller logs cache issues.
        }
    }

    func clearOfflineCache() {
        try? FileManager.default.removeItem(at: offlineFileURL)
    }

    // MARK: - LocalAuthentication biometrics

    func isBiometricAvailable() -> Bool {
        let context = LAContext()
        var error: NSError?
        return context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &error)
    }

    func promptBiometric(title: String, subtitle: String, callback: BiometricResultCallback) {
        let context = LAContext()
        context.localizedFallbackTitle = "Use password"
        var error: NSError?
        guard context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: &error) else {
            DispatchQueue.main.async {
                callback.onResult(passed: false)
            }
            return
        }

        let reason = subtitle.isEmpty ? title : subtitle
        context.evaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, localizedReason: reason) { success, _ in
            DispatchQueue.main.async {
                callback.onResult(passed: success)
            }
        }
    }

    // MARK: - Share sheet & theme appearance

    func shareText(title: String, text: String) {
        DispatchQueue.main.async {
            guard let presenter = Self.topViewController() else { return }
            let items: [Any] = URL(string: text).map { [$0] } ?? [text]
            let sheet = UIActivityViewController(activityItems: items, applicationActivities: nil)
            sheet.setValue(title, forKey: "subject")
            if let popover = sheet.popoverPresentationController {
                popover.sourceView = presenter.view
                popover.sourceRect = CGRect(x: presenter.view.bounds.midX, y: presenter.view.bounds.midY, width: 0, height: 0)
                popover.permittedArrowDirections = []
            }
            presenter.present(sheet, animated: true)
        }
    }

    func applyInterfaceStyle(themeKey: String) {
        DispatchQueue.main.async {
            let style: UIUserInterfaceStyle
            switch themeKey.lowercased() {
            case "light": style = .light
            case "dark": style = .dark
            default: style = .unspecified
            }
            for scene in UIApplication.shared.connectedScenes {
                guard let windowScene = scene as? UIWindowScene else { continue }
                for window in windowScene.windows {
                    window.overrideUserInterfaceStyle = style
                }
            }
        }
    }

    // MARK: - Build info

    func appVersionName() -> String {
        (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "8.0.0"
    }

    func defaultApiBaseUrl() -> String {
        let configured = (Bundle.main.infoDictionary?["PCCONNECT_API_BASE_URL"] as? String)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return configured.isEmpty ? "https://pcconnect.adamdeveloping.co.uk" : configured
    }

    func isDebugBuild() -> Bool {
        #if DEBUG
        return true
        #else
        return false
        #endif
    }

    // MARK: - Keychain helpers

    private func readOrCreateOfflineKey() -> SymmetricKey {
        if let existing = readKeychainData(account: offlineKeyAccount), existing.count == 32 {
            return SymmetricKey(data: existing)
        }
        let key = SymmetricKey(size: .bits256)
        let raw = key.withUnsafeBytes { Data($0) }
        writeKeychainData(raw, account: offlineKeyAccount)
        return key
    }

    private func writeKeychainData(_ data: Data, account: String) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: account,
        ]
        SecItemDelete(query as CFDictionary)

        var addQuery = query
        addQuery[kSecValueData as String] = data
        addQuery[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        SecItemAdd(addQuery as CFDictionary, nil)
    }

    private func readKeychainData(account: String) -> Data? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: account,
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var result: AnyObject?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        guard status == errSecSuccess else { return nil }
        return result as? Data
    }

    private func deleteKeychainData(account: String) {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: keychainService,
            kSecAttrAccount as String: account,
        ]
        SecItemDelete(query as CFDictionary)
    }

    private static func topViewController() -> UIViewController? {
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        let root = scenes.flatMap(\.windows).first(where: \.isKeyWindow)?.rootViewController
        var current = root
        while let presented = current?.presentedViewController {
            current = presented
        }
        return current
    }
}
