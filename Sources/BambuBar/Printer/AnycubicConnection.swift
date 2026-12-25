import Foundation

/// Watches a Kobra X through its Anycubic account. The cloud is asked once a minute, as often as other tools ask it, and
/// again soon after a command.
@MainActor
final class AnycubicConnection: PrinterLink {
    var onPhase: ((PrinterConnection.Phase) -> Void)?
    var onStatus: ((PrinterStatus) -> Void)?
    var onHeartbeat: (() -> Void)?
    var onAck: ((String, Bool, String?) -> Void)?

    private(set) var phase: PrinterConnection.Phase = .idle {
        didSet { if phase != oldValue { onPhase?(phase) } }
    }

    private var client: AnycubicCloudClient?
    private var printer = 0
    /// The job the last answer was about; commands name it, so they can't reach another one.
    private var job: Int?
    private var polling: Task<Void, Never>?
    private var lastPoll: Date?
    private var failures = 0
    private let base: URL
    private let interval: Double

    init(base: URL = AnycubicCloudClient.service, interval: Double = 60) {
        self.base = base
        self.interval = interval
    }

    func start(_ config: PrinterConfig, accessCode: String, insecure: Bool = false) {
        stop()
        guard let id = config.anycubicID else { return phase = .offline(String(localized: "This printer has to be added again.")) }
        printer = id
        client = AnycubicCloudClient(accessToken: accessCode, base: base)
        phase = .connecting
        poll()
    }

    func stop() {
        polling?.cancel()
        polling = nil
        client = nil
        job = nil
        lastPoll = nil
        failures = 0
        phase = .idle
    }

    /// Opening the panel asks for fresh values; the cloud isn't asked again within ten seconds for that.
    func refresh() {
        guard client != nil, lastPoll.map({ Date().timeIntervalSince($0) > min(10, interval) }) ?? true else { return }
        poll()
    }

    // MARK: - Commands

    func pause() { send("pause", .pause) }
    func resume() { send("resume", .resume) }
    func stopPrint() { send("stop", .stop) }
    /// Not offered for a Kobra X.
    func setSpeed(_ level: SpeedLevel) {}
    func setChamberLight(_ on: Bool, node: String) {}

    private func send(_ name: String, _ order: AnycubicCloudClient.Order) {
        guard phase == .online, let client, let job else { return }
        let printer = printer
        Task { [weak self] in
            do {
                try await client.send(order, printer: printer, job: job)
                self?.onAck?(name, true, nil)
            } catch {
                self?.onAck?(name, false, (error as? AnycubicCloudClient.Failure)?.message)
            }
            // The printer takes a moment, and the cloud another, to show what came of it.
            guard let self, self.client != nil else { return }
            self.poll(after: min(5, self.interval))
        }
    }

    // MARK: - Polling

    private func poll(after delay: Double = 0) {
        polling?.cancel()
        polling = Task { [weak self] in
            if delay > 0 { try? await Task.sleep(for: .seconds(delay)) }
            while !Task.isCancelled {
                guard let wait = await self?.pollOnce(), !Task.isCancelled else { return }
                try? await Task.sleep(for: .seconds(wait))
            }
        }
    }

    /// One round. Returns the seconds until the next, nil to stop asking.
    private func pollOnce() async -> Double? {
        guard let client else { return nil }
        lastPoll = Date()
        do {
            let info = try await client.printer(printer)
            guard AnycubicReport.isOnline(info) else {
                guard !Task.isCancelled else { return nil }
                failures = 0
                job = nil
                phase = .offline(String(localized: "Anycubic's cloud says the printer is offline."))
                return interval
            }
            let latest = try await client.latestJob(printer)
            guard !Task.isCancelled else { return nil }
            let status = AnycubicReport.status(printer: info, job: latest?.job, details: latest?.details)
            job = status.state.isActive ? AnycubicReport.int(latest?.job["id"]) : nil
            failures = 0
            onHeartbeat?()
            phase = .online
            onStatus?(status)
            return interval
        } catch {
            guard !Task.isCancelled else { return nil }
            let failure = error as? AnycubicCloudClient.Failure ?? .refused("")
            failures += 1
            if failure == .unauthorized {
                // It takes a new token from here; the person enters one in Settings.
                phase = .unauthorized
                return nil
            }
            // One lost answer doesn't take the printer offline.
            if phase != .online || failures > 1 { phase = .offline(failure.message) }
            return min(interval * 4, interval / 2 * pow(2, Double(min(failures, 4) - 1)))
        }
    }
}
