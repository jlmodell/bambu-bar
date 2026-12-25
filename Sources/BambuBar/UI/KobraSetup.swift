import SwiftUI

/// Adds an Anycubic Kobra X through its Anycubic account, below the other printers on the setup page. The printer stays
/// in its normal mode: LAN mode, which takes it off the account, isn't needed.
struct KobraSetup: View {
    @Environment(PrinterStore.self) private var store
    @Environment(Navigation.self) private var navigation

    @State private var expanded = false
    @State private var token = ""
    @State private var connecting = false
    @State private var problem: String?
    /// More than one Kobra X on the account: which to add.
    @State private var choices: [AnycubicCloudClient.Printer] = []

    var body: some View {
        DisclosureGroup("Add an Anycubic Kobra X", isExpanded: $expanded) {
            VStack(alignment: .leading, spacing: 10) {
                Text("Bambu Bar reaches a Kobra X through your Anycubic account, with the login Anycubic Slicer Next keeps on this Mac. LAN mode stays off. Sign in to the slicer, quit it, open it once more, then find the token here.")
                    .font(.system(size: 11.5, weight: .regular))
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                HStack {
                    Text("Login token").font(.system(size: 12)).foregroundStyle(.secondary).frame(width: 130, alignment: .leading)
                    SecureField("Login token", text: $token)
                        .textFieldStyle(.roundedBorder)
                        .frame(maxWidth: 280)
                        .onSubmit(connect)
                    AnycubicTokenButton(token: $token)
                    Spacer()
                }
                HStack(spacing: 12) {
                    Button(action: connect) {
                        HStack(spacing: 6) {
                            if connecting { ProgressView().controlSize(.small) }
                            Text(connecting ? "Finding Printer…" : "Connect")
                        }
                    }
                    .disabled(connecting || trimmed.isEmpty)
                    if let problem {
                        Label(problem, systemImage: "exclamationmark.triangle.fill")
                            .font(.system(size: 12))
                            .foregroundStyle(Palette.paused)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
                ForEach(choices) { printer in
                    Button("Add \(printer.name)") { add(printer) }
                }
            }
            .padding(.top, 8)
        }
        .font(.system(size: 12, weight: .medium))
        .onChange(of: token) {
            problem = nil
            choices = []
        }
    }

    private var trimmed: String { token.trimmingCharacters(in: .whitespacesAndNewlines) }

    private func connect() {
        guard !connecting, !trimmed.isEmpty else { return }
        let client = AnycubicCloudClient(accessToken: trimmed)
        problem = nil
        choices = []
        connecting = true
        Task {
            defer { connecting = false }
            do {
                let found = try await client.printers()
                if found.count == 1 {
                    add(found[0])
                } else if found.isEmpty {
                    problem = String(localized: "There's no Kobra X on this Anycubic account.")
                } else {
                    choices = found
                }
            } catch {
                problem = (error as? AnycubicCloudClient.Failure)?.message ?? error.localizedDescription
            }
        }
    }

    private func add(_ printer: AnycubicCloudClient.Printer) {
        let firstPrinter = !store.isConfigured
        store.connect(to: .anycubic(printer), accessCode: trimmed)
        navigation.addingPrinter = false
        if firstPrinter { navigation.presentFirstRunOnboardingIfNeeded() }
    }
}

/// Fills in the login Anycubic Slicer Next left in its log on this Mac.
struct AnycubicTokenButton: View {
    @Binding var token: String
    @State private var missing = false

    var body: some View {
        HStack(spacing: 8) {
            Button("Find in Anycubic Slicer") {
                Task {
                    // The logs can be long.
                    let found = await Task.detached { AnycubicCloudClient.tokenFromSlicer() }.value
                    missing = found == nil
                    if let found { token = found }
                }
            }
            if missing {
                Text("No login in the slicer's logs. Sign in there, quit it and open it again.")
                    .font(.system(size: 11.5)).foregroundStyle(Palette.paused)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}
