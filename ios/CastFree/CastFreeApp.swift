//  CastFreeApp.swift

import SwiftUI

@main
struct CastFreeApp: App {
    @StateObject private var receiver = ReceiverController()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(receiver)
        }
        .onChange(of: scenePhase) { phase in
            if phase == .active { receiver.appBecameActive() }
        }
    }
}
