import SwiftUI

/// Adds a Snapmaker U1 by its address, below the Bambu Lab printers on the setup page. The U1 runs Klipper, whose
/// Moonraker answers on the local network without an access code, so the address is all it takes.
struct SnapmakerSetup: View {
    @Environment(PrinterStore.self) private var store
    @Environment(Navigation.self) private var navigation

    @State private var expanded = false
    @State private var host = ""
    @State private var name = ""
    @State private var apiKey = ""
    @State private var connecting = false
    @State private var problem: String?

    var body: some View {
        DisclosureGroup("Add a Snapmaker U1", isExpanded: $expanded) {
            VStack(alignment: .leading, spacing: 10) {
                field("IP address") { TextField("IP address", text: $host, prompt: Text(verbatim: "192.168.1.60")) }
                field("Name") { TextField("Name", text: $name, prompt: Text("Optional")) }
                field("API key (optional)") { SecureField("API key (optional)", text: $apiKey) }
                Text("The address is on the printer's screen, in its network settings. It needs an API key only if you set Moonraker up to ask for one.")
                    .font(.system(size: 11.5, weight: .regular))
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                HStack(spacing: 12) {
                    Button(action: connect) {
                        HStack(spacing: 6) {
                            if connecting { ProgressView().controlSize(.small) }
                            Text(connecting ? "Finding Printer…" : "Connect")
                        }
                    }
                    .disabled(connecting || address.isEmpty)
                    if let problem {
                        Label(problem, systemImage: "exclamationmark.triangle.fill")
                            .font(.system(size: 12))
                            .foregroundStyle(Palette.paused)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
            }
            .padding(.top, 8)
        }
        .font(.system(size: 12, weight: .medium))
        .onChange(of: host) { problem = nil }
    }

    private var address: String { host.trimmingCharacters(in: .whitespacesAndNewlines) }

    private func field(_ title: LocalizedStringKey, @ViewBuilder input: () -> some View) -> some View {
        HStack {
            Text(title).font(.system(size: 12)).foregroundStyle(.secondary).frame(width: 130, alignment: .leading)
            input()
                .textFieldStyle(.roundedBorder)
                .frame(maxWidth: 280)
                .onSubmit(connect)
            Spacer()
        }
    }

    private func connect() {
        let (address, key) = (address, apiKey.trimmingCharacters(in: .whitespacesAndNewlines))
        guard !connecting, !address.isEmpty else { return }
        problem = nil
        connecting = true
        Task {
            let result = await MoonrakerClient.find(at: address, apiKey: key)
            connecting = false
            switch result {
            case .success(let found):
                let typed = name.trimmingCharacters(in: .whitespaces)
                let config = PrinterConfig(host: found.host, serial: found.product.identity(host: found.host),
                                           name: typed.isEmpty ? (found.product.deviceName.isEmpty ? "Snapmaker U1" : found.product.deviceName) : typed,
                                           modelCode: PrinterModel.snapmakerU1.code)
                let firstPrinter = !store.isConfigured
                store.connect(to: config, accessCode: key)
                navigation.addingPrinter = false
                if firstPrinter { navigation.presentFirstRunOnboardingIfNeeded() }
            case .failure(let failure):
                problem = failure.message
            }
        }
    }
}
