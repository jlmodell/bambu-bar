import Foundation

/// How a session talks to its printer: MQTT for Bambu Lab, Moonraker for the Snapmaker U1.
@MainActor
protocol PrinterLink: AnyObject {
    var onPhase: ((PrinterConnection.Phase) -> Void)? { get set }
    /// Any message from the printer, changed or not.
    var onHeartbeat: (() -> Void)? { get set }
    /// A command acknowledgement: command name, success, reason.
    var onAck: ((String, Bool, String?) -> Void)? { get set }

    func start(_ config: PrinterConfig, accessCode: String, insecure: Bool)
    func stop()
    func refresh()
    func pause()
    func resume()
    func stopPrint()
    func setSpeed(_ level: SpeedLevel)
    func setChamberLight(_ on: Bool, node: String)
}

extension PrinterConnection: PrinterLink {}

/// Watches a Snapmaker U1 by asking its Moonraker every few seconds, and backs off while it can't be reached.
@MainActor
final class MoonrakerConnection: PrinterLink {
    var onPhase: ((PrinterConnection.Phase) -> Void)?
    var onStatus: ((PrinterStatus) -> Void)?
    var onHeartbeat: (() -> Void)?
    var onAck: ((String, Bool, String?) -> Void)?

    private(set) var phase: PrinterConnection.Phase = .idle {
        didSet { if phase != oldValue { onPhase?(phase) } }
    }

    private var config: PrinterConfig?
    private var client: MoonrakerClient?
    private var polling: Task<Void, Never>?
    private var product: MoonrakerReport.Product?
    private var metadata: (file: String, value: MoonrakerReport.Metadata?)?
    private var lastStatus: PrinterStatus?
    /// Failed polls in a row. A single lost one doesn't take the printer offline.
    private var failures = 0

    func start(_ config: PrinterConfig, accessCode: String, insecure: Bool = false) {
        stop()
        let endpoint = config.endpoint
        self.config = config
        client = MoonrakerClient(host: endpoint.host, port: endpoint.port, apiKey: accessCode)
        phase = .connecting
        poll()
    }

    func stop() {
        polling?.cancel()
        polling = nil
        client = nil
        config = nil
        product = nil
        metadata = nil
        lastStatus = nil
        failures = 0
        phase = .idle
    }

    func refresh() { if client != nil { poll() } }

    // MARK: - Commands

    func pause() { send("pause", "/printer/print/pause") }
    func resume() { send("resume", "/printer/print/resume") }
    func stopPrint() { send("stop", "/printer/print/cancel") }

    /// Bambu's speed profiles have no counterpart on the U1, and nothing offers them for it.
    func setSpeed(_ level: SpeedLevel) {}

    func setChamberLight(_ on: Bool, node: String) {
        send("light", "/printer/gcode/script", body: ["script": "SET_LED LED=cavity_led WHITE=\(on ? 1 : 0) SYNC=0"])
    }

    /// Moonraker answers once the printer has carried the command out, which takes a while for a pause or a stop.
    private func send(_ name: String, _ path: String, body: [String: Any]? = nil) {
        guard phase == .online, let client else { return }
        Task { [weak self] in
            do {
                _ = try await client.request("POST", path, body: body, timeout: 120)
                self?.onAck?(name, true, nil)
            } catch MoonrakerClient.Failure.timedOut {
                // Still at it; the next reports show what came of it.
            } catch {
                self?.onAck?(name, false, (error as? MoonrakerClient.Failure)?.message)
            }
            self?.refresh()
        }
    }

    // MARK: - Polling

    private func poll() {
        polling?.cancel()
        polling = Task { [weak self] in
            while !Task.isCancelled {
                guard let delay = await self?.pollOnce(), !Task.isCancelled else { return }
                try? await Task.sleep(for: .seconds(delay))
            }
        }
    }

    /// One round. Returns the seconds until the next, nil to stop asking.
    private func pollOnce() async -> Double? {
        guard let client, let config else { return nil }
        do {
            var known = product
            if known == nil {
                let answered = try await client.product()
                guard !Task.isCancelled else { return nil }
                // The router may have handed this address to another U1: never show, or stop, the wrong printer.
                if !answered.serialNumber.isEmpty, answered.identity(host: config.host) != config.serial {
                    throw MoonrakerClient.Failure.unreachable(String(localized: "Another printer answered at this address."))
                }
                known = answered
            }
            guard let result = try await client.request("GET", MoonrakerReport.queryPath) as? [String: Any],
                  let objects = result["status"] as? [String: Any] else { throw MoonrakerClient.Failure.malformed }
            let file = MoonrakerReport.filename(objects)
            if let file, metadata?.file != file {
                // Not every file has metadata; asked for once, it isn't worth failing over.
                let info = try? await client.request("GET", MoonrakerReport.metadataPath(file)) as? [String: Any]
                guard !Task.isCancelled else { return nil }
                metadata = (file, info.map(MoonrakerReport.Metadata.init))
            }
            guard !Task.isCancelled else { return nil }
            guard let status = MoonrakerReport.status(from: objects, product: known, metadata: file == nil ? nil : metadata?.value)
            else { throw MoonrakerClient.Failure.refused(503, "") }
            product = known
            failures = 0
            onHeartbeat?()
            phase = .online
            publish(status)
            return status.state.isActive ? 2 : 5
        } catch {
            guard !Task.isCancelled else { return nil }
            return failed(error as? MoonrakerClient.Failure ?? .malformed)
        }
    }

    private func failed(_ failure: MoonrakerClient.Failure) -> Double? {
        failures += 1
        if failure == .unauthorized {
            // A missing key won't turn up by itself; wait for the person to enter it.
            phase = .unauthorized
            return nil
        }
        if phase == .online && failures < 3 { return 2 }
        // Whoever answers next has to say who it is again.
        product = nil
        phase = failure == .localNetworkDenied ? .localNetworkDenied : .offline(failure.message)
        let delays: [Double] = [2, 4, 8, 15, 30]
        return delays[min(failures - 1, delays.count - 1)]
    }

    private func publish(_ new: PrinterStatus) {
        var status = new
        if let last = lastStatus {
            // Keep the time the remaining minutes were measured at, so the finish time doesn't drift between reports.
            var same = status
            same.updatedAt = last.updatedAt
            if same == last { return }
            if status.remainingMinutes == last.remainingMinutes && status.progress == last.progress && status.state == last.state {
                status.updatedAt = last.updatedAt
            }
        }
        lastStatus = status
        onStatus?(status)
    }
}
