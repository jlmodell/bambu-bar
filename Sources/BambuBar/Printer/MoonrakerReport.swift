import Foundation

/// Turns what a Snapmaker U1 reports through Moonraker (Klipper's web API) into the same `PrinterStatus` a Bambu Lab
/// printer gives, so the panel, the widgets, history and notifications need no second path.
///
/// Object names follow Snapmaker's published firmware (github.com/Snapmaker/u1-klipper, `lava/printer.cfg`): four
/// toolheads `extruder`…`extruder3`, each with its own part fan (`fan`, then `fan_generic e1_fan`…), the
/// `cavity` sensor, `cavity_fan` as the auxiliary fan and `cavity_led` as the chamber light.
enum MoonrakerReport {
    static let extruders = ["extruder", "extruder1", "extruder2", "extruder3"]
    private static let partFans = ["fan", "fan_generic e1_fan", "fan_generic e2_fan", "fan_generic e3_fan"]

    /// What each poll asks for. Klipper answers an object it doesn't have with an empty one.
    static let objects = ["webhooks", "print_stats", "display_status", "virtual_sdcard", "toolhead", "heater_bed",
                          "temperature_sensor cavity", "fan_generic cavity_fan", "led cavity_led", "print_task_config",
                          "machine_state_manager"] + extruders + partFans

    static var queryPath: String {
        "/printer/objects/query?" + objects.map(escape).joined(separator: "&")
    }

    static func metadataPath(_ filename: String) -> String { "/server/files/metadata?filename=" + escape(filename) }

    private static func escape(_ text: String) -> String {
        let allowed = CharacterSet(charactersIn: "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")
        return text.addingPercentEncoding(withAllowedCharacters: allowed) ?? text
    }

    // MARK: - Who answered

    /// `product_info`, which Snapmaker adds to Moonraker's `/machine/system_info`.
    struct Product: Equatable {
        var machineType: String
        var serialNumber: String
        var deviceName: String
        var firmware: String?
        var nozzleDiameters: [Double]

        /// Nil for a Klipper printer that isn't Snapmaker's.
        init?(systemInfo result: [String: Any]) {
            guard let system = result["system_info"] as? [String: Any],
                  let info = system["product_info"] as? [String: Any],
                  let type = info["machine_type"] as? String else { return nil }
            machineType = type
            serialNumber = (info["serial_number"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines).uppercased()
            deviceName = (info["device_name"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            firmware = (info["firmware_version"] as? String).flatMap { $0.isEmpty ? nil : $0 }
            nozzleDiameters = (info["nozzle_diameter"] as? [Any] ?? []).compactMap(MoonrakerReport.double)
        }

        var isU1: Bool { machineType.uppercased().contains("U1") }

        /// The serial Bambu Bar files the printer under. The prefix keeps it apart from Bambu Lab's serials, whose
        /// first three characters name the model. A printer that doesn't know its serial goes by its address.
        func identity(host: String) -> String {
            let own = serialNumber.isEmpty ? String(host.map { $0.isLetter || $0.isNumber ? $0 : "-" }) : serialNumber
            return (PrinterModel.snapmakerU1.serialPrefix + own).uppercased()
        }
    }

    /// What the slicer wrote into the file being printed.
    struct Metadata: Equatable {
        var estimatedSeconds: Double?
        var layers: Int?

        init(_ result: [String: Any]) {
            estimatedSeconds = MoonrakerReport.double(result["estimated_time"]).flatMap { $0 > 0 ? $0 : nil }
            layers = MoonrakerReport.double(result["layer_count"]).flatMap { $0 > 0 ? Int($0) : nil }
        }
    }

    static func filename(_ objects: [String: Any]) -> String? {
        (section(objects, "print_stats")["filename"] as? String).flatMap { $0.isEmpty ? nil : $0 }
    }

    // MARK: - Status

    /// Nil until Klipper reports a print state (it's still starting).
    static func status(from objects: [String: Any], product: Product? = nil, metadata: Metadata? = nil) -> PrinterStatus? {
        let stats = section(objects, "print_stats")
        guard let reported = stats["state"] as? String else { return nil }
        var s = PrinterStatus()

        let elapsed = max(0, double(stats["print_duration"]) ?? 0)
        switch reported {
        // Klipper counts `print_duration` from the first extrusion, so it stays at zero while the U1 heats and levels.
        case "printing": s.state = elapsed < 1 ? .preparing : .printing
        case "paused": s.state = .paused
        case "complete": s.state = .finished
        case "cancelled": s.state = .failed; s.canceled = true
        case "error": s.state = .failed
        default: s.state = .idle
        }

        // Temperatures and fans of the toolhead in use; the others are parked.
        let active = extruders.firstIndex(of: section(objects, "toolhead")["extruder"] as? String ?? "") ?? 0
        s.nozzle = temperature(section(objects, extruders[active]))
        s.bed = temperature(section(objects, "heater_bed"))
        s.chamber = double(section(objects, "temperature_sensor cavity")["temperature"])
        s.partFan = percent(section(objects, partFans[active])["speed"])
        s.auxFan = percent(section(objects, "fan_generic cavity_fan")["speed"])
        // One white LED: [[red, green, blue, white]].
        if let color = (section(objects, "led cavity_led")["color_data"] as? [Any])?.first as? [Any] {
            s.chamberLightOn = color.contains { (double($0) ?? 0) > 0 }
        }

        if s.state != .idle {
            s.jobName = jobName(filename(objects) ?? "")
            let done = min(1, max(0, double(section(objects, "display_status")["progress"])
                ?? double(section(objects, "virtual_sdcard")["progress"]) ?? 0))
            s.progress = s.state == .finished ? 100 : min(99, Int(done * 100))
            let layers = stats["info"] as? [String: Any] ?? [:]
            s.layer = double(layers["current_layer"]).map { Int($0) } ?? 0
            s.totalLayers = double(layers["total_layer"]).map { Int($0) } ?? metadata?.layers ?? 0
            if s.state.isActive { s.remainingMinutes = remaining(elapsed: elapsed, done: done, estimate: metadata?.estimatedSeconds) }
        }
        if s.state == .preparing || s.state == .printing {
            s.stageID = stage(double(section(objects, "machine_state_manager")["action_code"]).map { Int($0) })
            if s.stageID == nil, s.state == .preparing {
                // No step named: say what it's waiting for.
                if s.bed.target - s.bed.current > 3 { s.stageID = 2 } else if s.nozzle.target - s.nozzle.current > 5 { s.stageID = 7 }
            }
        }

        let slots = spools(section(objects, "print_task_config"))
        if !slots.isEmpty {
            s.ams = [AMSUnit(id: 0, kind: .toolheads, humidity: nil, humidityLevel: nil, temperature: nil,
                             dryingMinutesLeft: 0, spools: slots)]
            s.activeSpoolID = Spool.toolheadBase + active
        }

        s.issues = issues(objects, stats: stats, state: s.state)
        s.firmware = product?.firmware
        if let sizes = product?.nozzleDiameters, active < sizes.count { s.nozzleDiameter = sizes[active] }
        return s
    }

    /// Minutes left: the slicer's estimate less the time printed, or, without one or once it has run out, the pace so far.
    static func remaining(elapsed: Double, done: Double, estimate: Double?) -> Int {
        var seconds = 0.0
        if let estimate, estimate > elapsed {
            seconds = estimate - elapsed
        } else if done > 0.01, elapsed > 0 {
            seconds = elapsed / done - elapsed
        }
        return seconds > 0 ? max(1, Int((seconds / 60).rounded())) : 0
    }

    /// "parts/Benchy_PLA.gcode" → "Benchy_PLA".
    static func jobName(_ file: String) -> String {
        let name = (file as NSString).lastPathComponent
        return name.lowercased().hasSuffix(".gcode") ? String(name.dropLast(6)) : name
    }

    /// Snapmaker's `ActionCode` (klippy/extras/machine_state_manager.py) as the stage Bambu Bar already has words for.
    private static func stage(_ action: Int?) -> Int? {
        switch action {
        case 1: return 13            // homing
        case 2, 136: return 11       // looking for the build plate
        case 132, 131: return 4      // switching or replenishing filament
        case 133: return 24          // loading
        case 135: return 22          // unloading
        case 200: return 14          // cleaning the nozzle
        case 256, 258: return 1      // bed leveling
        case 257: return 2           // heating the bed
        case 320, 321, 322, 323: return 8  // flow calibration
        case 384: return 3           // input shaping
        default: return nil
        }
    }

    /// One slot per toolhead, from the filament set (or read from its RFID tag) on the printer.
    private static func spools(_ config: [String: Any]) -> [Spool] {
        guard let loaded = config["filament_exist"] as? [Any] else { return [] }
        func text(_ key: String, _ i: Int) -> String {
            guard let list = config[key] as? [Any], i < list.count, let value = list[i] as? String,
                  value.uppercased() != "NONE" else { return "" }
            return value
        }
        return loaded.prefix(extruders.count).enumerated().map { i, value in
            let material = text("filament_type", i), sub = text("filament_sub_type", i), vendor = text("filament_vendor", i)
            let color = text("filament_color_rgba", i).uppercased()
            let rgba = color.count == 8 ? color : color.count == 6 ? color + "FF" : "FFFFFFFF"
            let name = [material, sub].filter { !$0.isEmpty }.joined(separator: " ")
            return Spool(id: Spool.toolheadBase + i, unit: 0, slot: i, material: material,
                         name: name.isEmpty ? String(localized: "Filament") : name, color: rgba, colors: [rgba], remain: nil,
                         isLoaded: (value as? Bool) ?? false, isBambu: false, brand: vendor.isEmpty ? nil : vendor)
        }
    }

    private static func issues(_ objects: [String: Any], stats: [String: Any], state: JobState) -> [PrinterIssue] {
        var found: [PrinterIssue] = []
        let host = section(objects, "webhooks")
        if let klipper = host["state"] as? String, klipper == "shutdown" || klipper == "error" {
            let message = firstLine(host["state_message"])
            found.append(PrinterIssue(id: "KLIPPER_\(klipper.uppercased())", severity: .fatal,
                                      message: message.isEmpty ? String(localized: "Klipper has stopped on the printer.") : message,
                                      wikiURL: nil))
        }
        let message = firstLine(stats["message"])
        if !message.isEmpty, state == .paused || (state == .failed && stats["state"] as? String == "error") {
            // Snapmaker numbers its faults: module, index, code.
            let fault = stats["exception"] as? [String: Any] ?? [:]
            let code = ["id", "index", "code"].compactMap { double(fault[$0]).map { String(Int($0)) } }
            found.append(PrinterIssue(id: code.isEmpty ? "KLIPPER_PRINT" : "U1_" + code.joined(separator: "_"),
                                      severity: state == .failed ? .fatal : .serious, message: message, wikiURL: nil))
        }
        return found
    }

    // MARK: - Values

    private static func section(_ objects: [String: Any], _ name: String) -> [String: Any] { objects[name] as? [String: Any] ?? [:] }

    fileprivate static func double(_ value: Any?) -> Double? {
        guard let number = value as? NSNumber else { return nil }
        return number.doubleValue.isFinite ? number.doubleValue : nil
    }

    private static func percent(_ value: Any?) -> Int? { double(value).map { Int((min(1, max(0, $0)) * 100).rounded()) } }

    private static func temperature(_ heater: [String: Any]) -> Temperature {
        Temperature(current: double(heater["temperature"]) ?? 0, target: double(heater["target"]) ?? 0)
    }

    private static func firstLine(_ value: Any?) -> String {
        (value as? String ?? "").split(whereSeparator: \.isNewline).first.map { $0.trimmingCharacters(in: .whitespaces) } ?? ""
    }
}

/// An HTTP response, as far as Moonraker's go: asked in HTTP/1.0, it comes unchunked and ends with the connection.
struct HTTPReply: Equatable {
    var status: Int
    var body: Data

    /// Nil while the response is incomplete. `closed`: nothing more is coming.
    init?(_ data: Data, closed: Bool) {
        guard let end = data.range(of: Data("\r\n\r\n".utf8)) else { return nil }
        let lines = String(decoding: data[data.startIndex..<end.lowerBound], as: UTF8.self).components(separatedBy: "\r\n")
        let first = lines[0].split(separator: " ")
        guard first.count >= 2, first[0].hasPrefix("HTTP/"), let status = Int(first[1]) else { return nil }
        let length = lines.dropFirst().first { $0.lowercased().hasPrefix("content-length:") }
            .flatMap { Int($0.dropFirst(15).trimmingCharacters(in: .whitespaces)) }
        let rest = data[end.upperBound...]
        if let length {
            guard length >= 0, rest.count >= length else { return nil }
            body = Data(rest.prefix(length))
        } else {
            guard closed else { return nil }
            body = Data(rest)
        }
        self.status = status
    }
}
