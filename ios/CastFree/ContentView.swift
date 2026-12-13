//  ContentView.swift

import SwiftUI
import UIKit

struct ContentView: View {
    @EnvironmentObject var rx: ReceiverController

    var body: some View {
        NavigationView {
            Form {
                statusSection
                addressSection
                statsSection
                playbackSection
                optionsSection
            }
            .navigationTitle("CastFree")
        }
        .navigationViewStyle(.stack)
    }

    // MARK: Sections

    private var statusSection: some View {
        Section {
            HStack(spacing: 14) {
                Image(systemName: statusIcon)
                    .font(.system(size: 30, weight: .semibold))
                    .foregroundColor(statusColor)
                    .frame(width: 44)
                VStack(alignment: .leading, spacing: 3) {
                    Text(rx.state.title)
                        .font(.title3.weight(.semibold))
                    if let ip = rx.peerIP {
                        Text("\(rx.peerName ?? "PC") · \(ip)")
                            .font(.subheadline)
                            .foregroundColor(.secondary)
                    } else {
                        Text("Listening on TCP \(String(rx.controlPort)) · UDP \(String(rx.audioPort))")
                            .font(.subheadline)
                            .foregroundColor(.secondary)
                    }
                }
            }
            .padding(.vertical, 6)

            if let err = rx.errorMessage {
                Label(err, systemImage: "exclamationmark.triangle.fill")
                    .foregroundColor(.orange)
                    .font(.footnote)
            }
        }
    }

    private var addressSection: some View {
        Section {
            if rx.localAddresses.isEmpty {
                Text("No network interfaces. Turn on Personal Hotspot and connect the USB cable.")
                    .font(.footnote)
                    .foregroundColor(.secondary)
            }
            ForEach(rx.localAddresses) { addr in
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(addr.address)
                            .font(.body.monospacedDigit().weight(addr.isUSBTether ? .semibold : .regular))
                            .foregroundColor(addr.isUSBTether ? .green : .primary)
                        Text("\(addr.label) (\(addr.interface))")
                            .font(.caption)
                            .foregroundColor(.secondary)
                    }
                    Spacer()
                    if addr.isUSBTether {
                        Image(systemName: "cable.connector")
                            .foregroundColor(.green)
                    }
                }
                .contextMenu {
                    Button("Copy IP") { UIPasteboard.general.string = addr.address }
                }
            }
        } header: {
            Text("This iPhone")
        } footer: {
            Text("The PC app auto-detects 172.20.10.1 over USB tethering. On Wi-Fi, enter the IP shown above.")
        }
    }

    private var statsSection: some View {
        Section("Stream") {
            stat("Format", rx.streamSampleRate > 0
                 ? "\(rx.streamSampleRate) Hz · stereo · \(rx.streamFormat.displayName)"
                 : "—")
            VStack(alignment: .leading, spacing: 6) {
                HStack {
                    Text("Buffer")
                    Spacer()
                    Text(String(format: "%.0f / %d ms", rx.bufferMs, rx.targetMs))
                        .monospacedDigit()
                        .foregroundColor(.secondary)
                }
                ProgressView(value: rx.bufferFill)
                    .tint(bufferTint)
            }
            stat("Bitrate", String(format: "%.0f kbps", rx.bitrateKbps))
            stat("Packets", "\(rx.packetsReceived) rx · \(rx.packetsLost) lost (\(String(format: "%.2f", rx.lossPercent))%)")
            stat("Underruns", "\(rx.underruns)")
            stat("Clock drift fix", "\(rx.driftPpm) ppm")
            stat("Output", "\(rx.route.isEmpty ? "—" : rx.route) · \(String(format: "%.0f", rx.outputLatencyMs)) ms")
        }
    }

    private var playbackSection: some View {
        Section("Playback") {
            HStack(spacing: 12) {
                Button {
                    rx.muted.toggle()
                } label: {
                    Image(systemName: rx.muted ? "speaker.slash.fill" : "speaker.wave.2.fill")
                        .frame(width: 26)
                }
                .buttonStyle(.borderless)
                Slider(value: $rx.volume, in: 0...1)
                    .disabled(rx.muted)
                Text("\(Int(rx.volume * 100))%")
                    .monospacedDigit()
                    .frame(width: 44, alignment: .trailing)
                    .foregroundColor(.secondary)
            }
            Toggle("Mute", isOn: $rx.muted)
            Picker("Latency", selection: $rx.latencyChoice) {
                ForEach(LatencyChoice.allCases) { choice in
                    Text(choice.title).tag(choice)
                }
            }
        }
    }

    private var optionsSection: some View {
        Section {
            Toggle("Keep screen awake", isOn: $rx.keepAwake)
            Toggle("Mix with other apps", isOn: $rx.mixWithOthers)
        } header: {
            Text("Options")
        } footer: {
            Text("Audio keeps playing when you lock the screen or switch apps. Turn on Mix with other apps to play alongside music on the phone.")
        }
    }

    // MARK: Helpers

    private func stat(_ title: String, _ value: String) -> some View {
        HStack {
            Text(title)
            Spacer()
            Text(value)
                .monospacedDigit()
                .foregroundColor(.secondary)
                .multilineTextAlignment(.trailing)
        }
    }

    private var statusIcon: String {
        switch rx.state {
        case .waiting: return "antenna.radiowaves.left.and.right"
        case .connected: return "link"
        case .streaming: return "waveform"
        }
    }

    private var statusColor: Color {
        switch rx.state {
        case .waiting: return .secondary
        case .connected: return .orange
        case .streaming: return .green
        }
    }

    private var bufferTint: Color {
        if rx.bufferMs <= 0.5 { return .gray }
        let ratio = rx.bufferMs / Double(max(rx.targetMs, 1))
        if ratio < 0.4 || ratio > 1.8 { return .orange }
        return .green
    }
}
