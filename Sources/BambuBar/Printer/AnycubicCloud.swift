import CryptoKit
import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// The Anycubic account a Kobra X belongs to, through the web service Anycubic's own slicer and app use. It lets the
/// printer stay in its normal cloud mode, where nothing on the local network answers without LAN mode.
///
/// Anycubic doesn't document this service. What's here follows the interoperability work of the Home Assistant
/// community (github.com/WaresWichall/hass-anycubic_cloud and its successors), and can stop working when Anycubic
/// changes something.
struct AnycubicCloudClient: Sendable {
    enum Failure: Error, Equatable {
        /// The login token has expired, or Anycubic doesn't take it.
        case unauthorized
        case unreachable(String)
        /// Anycubic answered with an error, in its own words.
        case refused(String)

        var message: String {
            switch self {
            case .unauthorized: return String(localized: "Anycubic didn't accept the login token. It may have expired.")
            case .unreachable(let reason): return reason
            case .refused(let reason):
                return reason.isEmpty ? String(localized: "Anycubic's cloud returned an error.")
                    : String(localized: "Anycubic's cloud answered: \(reason)")
            }
        }
    }

    static let service = URL(string: "https://cloud-universe.anycubic.com/p/p/workbench/api")!
    /// How Anycubic Slicer Next introduces itself. The same for everyone, and published: these identify the slicer,
    /// not a person or an account.
    private static let appID = "f9b3528877c94d5c9c5af32245db46ef"
    private static let appKey = "0cf75926606049a3937f56b0373b99fb"
    private static let appVersion = "V3.0.0"

    /// The slicer's login ("access token", a JWT good for about 90 days). Lives in the Keychain.
    var accessToken: String
    var base = Self.service

    // MARK: - What it's asked for

    struct Printer: Equatable, Identifiable, Sendable {
        var id: Int
        var name: String
    }

    /// The account's Kobra X printers.
    func printers() async throws -> [Printer] {
        guard let list = try await get("/work/printer/getPrinters") as? [[String: Any]] else { throw Failure.refused("") }
        return list.compactMap { entry in
            guard let id = AnycubicReport.int(entry["id"]), AnycubicReport.isKobraX(entry) else { return nil }
            return Printer(id: id, name: (entry["name"] as? String ?? "").trimmingCharacters(in: .whitespaces))
        }
    }

    func printer(_ id: Int) async throws -> [String: Any] {
        guard let info = try await get("/v2/printer/info", ["id": String(id)]) as? [String: Any] else { throw Failure.refused("") }
        return info
    }

    /// The printer's newest job, with the settings only its own page has. Nil when it hasn't printed yet.
    func latestJob(_ printer: Int) async throws -> (job: [String: Any], details: [String: Any]?)? {
        guard let jobs = try await get("/work/project/getProjects", ["page": "1", "limit": "50"], emptyIsFine: true) as? [[String: Any]],
              let job = jobs.first(where: { AnycubicReport.int($0["printer_id"]) == printer }) else { return nil }
        guard let id = AnycubicReport.int(job["id"]), AnycubicReport.isActive(job) else { return (job, nil) }
        // Target temperatures and the fan; the job is worth showing without them.
        return (job, try? await get("/v2/project/info", ["id": String(id)]) as? [String: Any])
    }

    enum Order: Int { case pause = 2, resume = 3, stop = 4 }

    /// Sent once and never repeated: a second stop could reach the next job.
    func send(_ order: Order, printer: Int, job: Int) async throws {
        let body: [String: Any] = ["order_id": order.rawValue, "printer_id": printer, "project_id": job,
                                   "data": NSNull(), "ams_info": NSNull(), "settings": NSNull()]
        let token = try await AnycubicLogins.shared.token(for: self)
        let answer = try await call("POST", "/work/operation/sendOrder", body: body, token: token)
        guard let data = answer["data"], !(data is NSNull) else { throw Failure.refused(answer["msg"] as? String ?? "") }
    }

    // MARK: - Asking

    private func get(_ path: String, _ query: [String: String] = [:], emptyIsFine: Bool = false) async throws -> Any? {
        for attempt in 0..<2 {
            let token = try await AnycubicLogins.shared.token(for: self)
            let answer = try await call("GET", path, query: query, token: token)
            if let data = answer["data"], !(data is NSNull) { return data }
            // No data: either there is none, or the session ended. The account page tells which.
            let account = try await call("GET", "/user/profile/userInfo", token: token)
            if let data = account["data"], !(data is NSNull) {
                if emptyIsFine { return nil }
                throw Failure.refused(answer["msg"] as? String ?? "")
            }
            let reason = account["msg"] as? String ?? ""
            if Self.isPassing(reason) || attempt == 1 { throw Failure.refused(reason) }
            await AnycubicLogins.shared.forget(token, for: self)
        }
        throw Failure.refused("")
    }

    /// Trades the slicer's login for the session token the other calls want.
    fileprivate func logIn() async throws -> String {
        if let expiry = Self.expiry(of: accessToken), expiry < Date() { throw Failure.unauthorized }
        let answer = try await call("POST", "/v3/public/loginWithAccessToken",
                                    body: ["device_type": "pcf", "access_token": accessToken], token: nil)
        if let token = (answer["data"] as? [String: Any])?["token"] as? String, !token.isEmpty { return token }
        let reason = answer["msg"] as? String ?? ""
        throw Self.isPassing(reason) ? Failure.refused(reason) : Failure.unauthorized
    }

    /// Maintenance and rate limits, which say nothing about the login.
    private static func isPassing(_ reason: String) -> Bool {
        let text = reason.lowercased()
        return text == "request error" || text.contains("frequent") || text.contains("maintenance")
    }

    private func call(_ method: String, _ path: String, query: [String: String] = [:], body: [String: Any]? = nil,
                      token: String?) async throws -> [String: Any] {
        var parts = URLComponents(url: base.appendingPathComponent(path), resolvingAgainstBaseURL: false)!
        if !query.isEmpty { parts.queryItems = query.sorted { $0.key < $1.key }.map { URLQueryItem(name: $0.key, value: $0.value) } }
        var request = URLRequest(url: parts.url!, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 30)
        request.httpMethod = method
        for (name, value) in Self.headers(nonce: UUID().uuidString.lowercased(), milliseconds: Int(Date().timeIntervalSince1970 * 1000)) {
            request.setValue(value, forHTTPHeaderField: name)
        }
        if let token { request.setValue(token, forHTTPHeaderField: "XX-Token") }
        if let body { request.httpBody = try JSONSerialization.data(withJSONObject: body) }
        let reply: (Data, URLResponse)
        do {
            reply = try await Self.session.data(for: request)
        } catch {
            throw Failure.unreachable(String(localized: "Anycubic's cloud can't be reached."))
        }
        guard let json = try? JSONSerialization.jsonObject(with: reply.0) as? [String: Any] else {
            throw Failure.unreachable(String(localized: "Anycubic's cloud can't be reached."))
        }
        return json
    }

    /// Every call is signed with the time and a one-off number.
    static func headers(nonce: String, milliseconds: Int) -> [String: String] {
        let signed = "\(appID)\(milliseconds)\(appVersion)\(appKey)\(nonce)\(appID)"
        let signature = Insecure.MD5.hash(data: Data(signed.utf8)).map { String(format: "%02x", $0) }.joined()
        return ["Xx-Device-Type": "pcf", "Xx-Is-Cn": "1", "Xx-Nonce": nonce, "Xx-Signature": signature,
                "Xx-Timestamp": String(milliseconds), "Xx-Version": appVersion, "XX-LANGUAGE": "US", "Content-Type": "application/json"]
    }

    /// Keeps nothing on disk: no cache, no cookies.
    private static let session = URLSession(configuration: .ephemeral)

    // MARK: - The login token

    /// When a token stops working, as written inside it.
    static func expiry(of token: String) -> Date? {
        let parts = token.split(separator: ".")
        guard parts.count == 3 else { return nil }
        var payload = parts[1].replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        payload += String(repeating: "=", count: (4 - payload.count % 4) % 4)
        guard let data = Data(base64Encoded: payload),
              let claims = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let seconds = AnycubicReport.number(claims["exp"]) else { return nil }
        return Date(timeIntervalSince1970: seconds)
    }

    /// The newest login Anycubic Slicer Next wrote to its own log on this Mac when it signed in. Read only when the
    /// person presses the button for it.
    static func tokenFromSlicer(logs: URL = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent("Library/Application Support/AnycubicSlicerNext/log")) -> String? {
        let files = (try? FileManager.default.contentsOfDirectory(at: logs, includingPropertiesForKeys: [.contentModificationDateKey])) ?? []
        func changed(_ file: URL) -> Date {
            (try? file.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast
        }
        for file in files.filter({ $0.lastPathComponent.hasPrefix("debug_") }).sorted(by: { changed($0) > changed($1) }) {
            guard let data = try? Data(contentsOf: file, options: .mappedIfSafe) else { continue }
            if let token = token(inLog: String(decoding: data, as: UTF8.self)) { return token }
        }
        return nil
    }

    /// The last login in a log's text: `id_token=eyJ…` or, from older versions, `accessToken = eyJ…`.
    static func token(inLog text: String) -> String? {
        let pattern = #"(?:accessToken\s*=\s*|id_token=)(eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)"#
        guard let expression = try? NSRegularExpression(pattern: pattern),
              let match = expression.matches(in: text, range: NSRange(text.startIndex..., in: text)).last,
              let range = Range(match.range(at: 1), in: text) else { return nil }
        return String(text[range])
    }
}

extension PrinterConfig {
    /// A Kobra X from the account. It has no address here, only its maker's cloud.
    static func anycubic(_ printer: AnycubicCloudClient.Printer) -> PrinterConfig {
        PrinterConfig(host: "Anycubic Cloud", serial: "\(PrinterModel.anycubicKobraX.serialPrefix)\(printer.id)",
                      name: printer.name.isEmpty ? PrinterModel.anycubicKobraX.name : printer.name,
                      modelCode: PrinterModel.anycubicKobraX.code)
    }
}

/// Session tokens by login, shared by an account's printers: Anycubic refuses logins that follow each other closely.
private actor AnycubicLogins {
    static let shared = AnycubicLogins()
    private var logins: [String: Task<String, Error>] = [:]

    func token(for client: AnycubicCloudClient) async throws -> String {
        if let known = logins[client.accessToken] { return try await known.value }
        let login = Task { try await client.logIn() }
        logins[client.accessToken] = login
        do { return try await login.value } catch {
            logins[client.accessToken] = nil
            throw error
        }
    }

    func forget(_ token: String, for client: AnycubicCloudClient) async {
        if let known = logins[client.accessToken], (try? await known.value) == token { logins[client.accessToken] = nil }
    }
}

/// Turns what Anycubic's cloud says about a Kobra X into the `PrinterStatus` the rest of the app shows.
enum AnycubicReport {
    /// Anycubic's number for the model.
    private static let kobraX = 20030

    static func isKobraX(_ printer: [String: Any]) -> Bool {
        int(printer["machine_type"]) == kobraX || (printer["model"] as? String ?? "").lowercased().hasSuffix("kobra x")
    }

    static func isOnline(_ printer: [String: Any]) -> Bool { int(printer["device_status"]) == 1 }

    /// Printing, downloading, checking, heating, slicing or leveling, or one of the codes a Kobra X uses in between.
    static func isActive(_ job: [String: Any]) -> Bool { ![nil, 2, 3].contains(int(job["print_status"])) }

    static func status(printer: [String: Any], job: [String: Any]? = nil, details: [String: Any]? = nil) -> PrinterStatus {
        var s = PrinterStatus()
        let progress = min(100, max(0, int(job?["progress"]) ?? 0))
        let settings = object(job?["settings"])
        let layer = int(settings["curr_layer"]) ?? 0

        switch int(job?["print_status"]) {
        case nil: s.state = .idle
        case 1: s.state = .printing
        case 2: s.state = .finished
        case 3: s.state = .failed
        case 4, 5, 7: s.state = .preparing
        case 6: s.state = .preparing; s.stageID = 2
        case 9: s.state = .preparing; s.stageID = 1
        // Seen on the Kobra X alone: heating before a print, changing filament during one.
        case 19, 26, 27, 29, 30:
            if int(printer["is_printing"]) != 2 { s.state = .idle } else { s.state = progress == 0 && layer == 0 ? .preparing : .printing }
        default: s.state = .idle
        }
        if s.state == .printing || s.state == .preparing, int(job?["pause"]) ?? 0 != 0 { s.state = .paused; s.stageID = nil }

        let now = printer["parameter"] as? [String: Any] ?? [:]
        let goal = s.state.isActive ? details?["temp"] as? [String: Any] ?? [:] : [:]
        s.nozzle = Temperature(current: number(now["curr_nozzle_temp"]) ?? 0, target: number(goal["target_nozzle_temp"]) ?? 0)
        s.bed = Temperature(current: number(now["curr_hotbed_temp"]) ?? 0, target: number(goal["target_hotbed_temp"]) ?? 0)
        if s.state.isActive { s.partFan = int(details?["fan_speed_pct"]).map { min(100, max(0, $0)) } }

        if s.state != .idle, let job {
            s.jobName = MoonrakerReport.jobName(job["gcode_name"] as? String ?? "")
            s.taskID = int(job["id"]).map(String.init)
            s.progress = s.state == .finished ? 100 : min(99, progress)
            s.layer = layer
            s.totalLayers = int(settings["total_layers"]) ?? 0
            // Whole minutes.
            if s.state.isActive { s.remainingMinutes = max(0, int(job["remain_time"]) ?? 0) }
            let reason = text(job["reason"])
            // Often only a number, which would tell nobody anything.
            if !reason.isEmpty, Int(reason) == nil, s.state.isActive || s.state == .failed {
                s.issues = [PrinterIssue(id: "ANYCUBIC_PRINT", severity: s.state == .failed ? .fatal : .serious, message: reason, wikiURL: nil)]
            }
            // Anycubic has one state for stopped and failed; without a reason it was stopped.
            if s.state == .failed { s.canceled = reason.isEmpty || reason == "0" }
        }

        fill(&s, from: printer["multi_color_box"])
        s.firmware = (printer["version"] as? [String: Any])?["firmware_version"] as? String
        s.nozzleDiameter = number(printer["nozzle_diameter"]).flatMap { $0 > 0 ? $0 : nil } ?? s.nozzleDiameter
        return s
    }

    /// The four spools on the printer (box -1) and any ACE beside it.
    private static func fill(_ s: inout PrinterStatus, from value: Any?) {
        let boxes = value as? [[String: Any]] ?? (value as? [String: Any]).map { [$0] } ?? []
        var units: [AMSUnit] = []
        for box in boxes {
            guard let id = int(box["id"]), (-1...24).contains(id), let slots = box["slots"] as? [[String: Any]], !slots.isEmpty else { continue }
            let unit = id + 1
            let spools = slots.enumerated().map { position, slot -> Spool in
                let index = int(slot["index"]) ?? position
                let color = hex(slot["color"])
                let group = (slot["color_group"] as? [Any] ?? []).map { hex($0) }
                let loaded = int(slot["status"]) == 5
                let material = loaded ? text(slot["type"]) : ""
                // Only a spool the printer recognised by its tag has a level; a zero means it doesn't know.
                let level = loaded && int(slot["edit_status"]) == 0 ? int(slot["consumables_percent"]).flatMap { (1...100).contains($0) ? $0 : nil } : nil
                return Spool(id: Spool.anycubicBase + unit * 8 + index, unit: unit, slot: index, material: material,
                             name: material.isEmpty ? String(localized: "Filament") : material, color: color,
                             colors: group.isEmpty ? [color] : group, remain: level, isLoaded: loaded, isBambu: false)
            }
            // The rack has no sensors of its own.
            let humidity = unit == 0 ? nil : int(box["humidity"]).flatMap { (1...100).contains($0) ? $0 : nil }
            units.append(AMSUnit(id: unit, kind: unit == 0 ? .rack : .ace, humidity: humidity, humidityLevel: nil,
                                 temperature: unit == 0 ? nil : number(box["temp"]), dryingMinutesLeft: 0, spools: spools))
            if let active = int(box["loaded_slot"]), active >= 0, let spool = spools.first(where: { $0.slot == active }) {
                s.activeSpoolID = spool.id
            }
        }
        s.ams = units.sorted { $0.id < $1.id }
    }

    // MARK: - Values. The service sends numbers as text now and then, and objects as JSON in a string.

    static func number(_ value: Any?) -> Double? {
        if let text = value as? String { return Double(text) }
        guard let number = value as? NSNumber, number.doubleValue.isFinite else { return nil }
        return number.doubleValue
    }

    static func int(_ value: Any?) -> Int? { number(value).flatMap { abs($0) < 1e15 ? Int($0) : nil } }

    private static func text(_ value: Any?) -> String {
        if let text = value as? String { return text.trimmingCharacters(in: .whitespacesAndNewlines) }
        return int(value).map(String.init) ?? ""
    }

    private static func object(_ value: Any?) -> [String: Any] {
        if let object = value as? [String: Any] { return object }
        guard let text = value as? String else { return [:] }
        return (try? JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any]) ?? [:]
    }

    /// [175, 175, 175] or [175, 175, 175, 255] → "AFAFAFFF".
    private static func hex(_ value: Any?) -> String {
        let parts = (value as? [Any] ?? []).compactMap(int).map { min(255, max(0, $0)) }
        guard parts.count >= 3 else { return "FFFFFFFF" }
        return parts.prefix(3).map { String(format: "%02X", $0) }.joined() + "FF"
    }
}
