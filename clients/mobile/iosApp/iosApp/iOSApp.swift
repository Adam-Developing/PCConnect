import ComposeApp
import SwiftUI

struct ComposeView: UIViewControllerRepresentable {
    private let bridge = IosPlatformBridgeImpl()

    func makeUIViewController(context: Context) -> UIViewController {
        MainViewControllerKt.MainViewController(platformBridge: bridge)
    }

    func updateUIViewController(_ uiViewController: UIViewController, context: Context) {}
}

@main
struct iOSApp: App {
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            ZStack {
                ComposeView()
                    .ignoresSafeArea(.all)

                if scenePhase != .active && MainViewControllerKt.isIosPrivacyShieldRequired() {
                    Color(UIColor.systemBackground)
                        .ignoresSafeArea()
                        .overlay(
                            VStack(spacing: 14) {
                                Image("PCConnectLogo")
                                    .resizable()
                                    .aspectRatio(contentMode: .fill)
                                    .frame(width: 64, height: 64)
                                    .clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
                                Text("PCConnect")
                                    .font(.system(size: 20, weight: .semibold))
                            }
                        )
                        .transition(.opacity)
                }
            }
        }
    }
}
