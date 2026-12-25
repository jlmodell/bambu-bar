import Foundation
import Network

/// One HTTP request at a time to a Klipper printer's Moonraker. It goes through Network.framework, as the MQTT client
/// does: the printer speaks plain HTTP on the local network, and macOS says when it keeps the app off that network.
struct MoonrakerClient {
    static let defaultPort: UInt16 = 7125

    enum Failure: Error, Equatable {
        /// Moonraker wants an API key, or doesn't take this one.
        case unauthorized
        case localNetworkDenied
        case unreachable(String)
        case timedOut
        /// Moonraker answered with an error: its code and its own words.
        case refused(Int, String)
        case malformed

        var message: String {
            switch self {
            case .unauthorized: return String(localized: "The printer asks for a Moonraker API key.")
            case .localNetworkDenied: return LocalNetwork.advice
            case .unreachable(let reason): return reason
            case .timedOut: return String(localized: "The printer didn't answer.")
            case .refused(503, _): return String(localized: "Klipper isn't ready on the printer.")
            case .refused(_, let text): return text
            case .malformed: return String(localized: "That address didn't answer as a Snapmaker U1.")
            }
        }
    }

    var host: String
    var port: UInt16
    var apiKey: String

    /// Sends a request and returns the `result` Moonraker wraps its answers in.
    func request(_ method: String = "GET", _ path: String, body: [String: Any]? = nil, timeout: TimeInterval = 10) async throws -> Any {
        var head = "\(method) \(path) HTTP/1.0\r\nHost: \(host)\r\nAccept: application/json\r\nConnection: close\r\n"
        let key = apiKey.filter { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-" || $0 == "_") }
        if !key.isEmpty { head += "X-Api-Key: \(key)\r\n" }
        var content = Data()
        if let body {
            content = try JSONSerialization.data(withJSONObject: body)
            head += "Content-Type: application/json\r\n"
        }
        if method != "GET" { head += "Content-Length: \(content.count)\r\n" }
        let message = Data((head + "\r\n").utf8) + content
        let (host, port) = (host, port)
        let reply: HTTPReply = try await withCheckedThrowingContinuation { continuation in
            Exchange(message) { continuation.resume(with: $0) }.start(host: host, port: port, timeout: timeout)
        }
        let json = try? JSONSerialization.jsonObject(with: reply.body) as? [String: Any]
        guard reply.status == 200 else {
            if reply.status == 401 || reply.status == 403 { throw Failure.unauthorized }
            let text = (json?["error"] as? [String: Any])?["message"] as? String
            throw Failure.refused(reply.status, text ?? "HTTP \(reply.status)")
        }
        guard let result = json?["result"] else { throw Failure.malformed }
        return result
    }

    func product() async throws -> MoonrakerReport.Product {
        guard let result = try await request("GET", "/machine/system_info") as? [String: Any],
              let product = MoonrakerReport.Product(systemInfo: result), product.isU1 else { throw Failure.malformed }
        return product
    }

    /// A U1 at a typed address: its identity, and the address to save.
    struct Found { var product: MoonrakerReport.Product; var host: String }

    /// Tries Moonraker's own port, then the web interface's, which passes requests on.
    static func find(at address: String, apiKey: String) async -> Result<Found, Failure> {
        let typed = PrinterConfig(host: address, serial: "", name: "", modelCode: PrinterModel.snapmakerU1.code).endpoint
        let ports = address.contains(":") ? [typed.port] : [defaultPort, 80]
        var first: Failure?
        for port in ports {
            do {
                let product = try await MoonrakerClient(host: typed.host, port: port, apiKey: apiKey).product()
                return .success(Found(product: product, host: port == defaultPort ? typed.host : "\(typed.host):\(port)"))
            } catch {
                let failure = error as? Failure ?? .malformed
                if failure == .unauthorized || failure == .localNetworkDenied { return .failure(failure) }
                first = first ?? failure
            }
        }
        return .failure(first ?? .malformed)
    }

    /// One connection, one request, one response. Everything after `start` happens on `queue`.
    private final class Exchange: @unchecked Sendable {
        private let queue = DispatchQueue(label: "dev.rolottr.BambuBar.moonraker")
        private let message: Data
        private let completion: (Result<HTTPReply, Error>) -> Void
        private var connection: NWConnection?
        private var received = Data()
        private var done = false
        private static let limit = 8 * 1024 * 1024

        init(_ message: Data, completion: @escaping (Result<HTTPReply, Error>) -> Void) {
            self.message = message
            self.completion = completion
        }

        func start(host: String, port: UInt16, timeout: TimeInterval) {
            let tcp = NWProtocolTCP.Options()
            tcp.connectionTimeout = Int(min(timeout, 10))
            let connection = NWConnection(host: NWEndpoint.Host(host), port: NWEndpoint.Port(rawValue: port) ?? 7125,
                                          using: NWParameters(tls: nil, tcp: tcp))
            self.connection = connection
            // The handler keeps the exchange alive until it finishes.
            connection.stateUpdateHandler = { [self] state in handle(state) }
            queue.asyncAfter(deadline: .now() + timeout) { [weak self] in self?.finish(.failure(Failure.timedOut)) }
            connection.start(queue: queue)
        }

        private func handle(_ state: NWConnection.State) {
            switch state {
            case .ready:
                connection?.send(content: message, completion: .contentProcessed { [self] error in
                    if let error { finish(.failure(Failure.unreachable(MQTTClient.describe(error)))) }
                })
                receive()
            case .waiting(let error), .failed(let error):
                if connection?.currentPath?.unsatisfiedReason == .localNetworkDenied {
                    finish(.failure(Failure.localNetworkDenied))
                } else {
                    finish(.failure(Failure.unreachable(MQTTClient.describe(error))))
                }
            default:
                break
            }
        }

        private func receive() {
            connection?.receive(minimumIncompleteLength: 1, maximumLength: 256 * 1024) { [self] data, _, complete, error in
                guard !done else { return }
                if let data { received.append(data) }
                if let reply = HTTPReply(received, closed: complete || error != nil) {
                    finish(.success(reply))
                } else if let error {
                    finish(.failure(Failure.unreachable(MQTTClient.describe(error))))
                } else if complete || received.count > Self.limit {
                    finish(.failure(Failure.malformed))
                } else {
                    receive()
                }
            }
        }

        private func finish(_ result: Result<HTTPReply, Error>) {
            guard !done else { return }
            done = true
            connection?.stateUpdateHandler = nil
            connection?.cancel()
            connection = nil
            completion(result)
        }
    }
}
