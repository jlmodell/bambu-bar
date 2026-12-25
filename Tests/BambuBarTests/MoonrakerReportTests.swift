import XCTest

/// The Snapmaker U1's Moonraker answers, as Bambu Bar's status. The object shapes follow Snapmaker's published firmware
/// (u1-klipper, u1-moonraker); the values are made up.
final class MoonrakerReportTests: XCTestCase {
    private func objects(_ state: String, _ changes: (inout [String: Any]) -> Void = { _ in }) throws -> [String: Any] {
        let json = """
        {"webhooks": {"state": "ready", "state_message": "Printer is ready"},
         "print_stats": {"filename": "parts/Benchy_PLA.gcode", "total_duration": 700.0, "print_duration": 600.0, "filament_used": 900.0,
                         "state": "\(state)", "exception": {}, "message": "", "info": {"total_layer": 240, "current_layer": 60}},
         "display_status": {"progress": 0.254, "message": null},
         "virtual_sdcard": {"progress": 0.31, "is_active": true},
         "toolhead": {"extruder": "extruder2"},
         "heater_bed": {"temperature": 59.8, "target": 60.0, "power": 0.2},
         "extruder": {"temperature": 31.0, "target": 0.0}, "extruder1": {"temperature": 32.0, "target": 0.0},
         "extruder2": {"temperature": 219.6, "target": 220.0}, "extruder3": {"temperature": 33.0, "target": 0.0},
         "fan": {"speed": 0.0, "rpm": null}, "fan_generic e1_fan": {"speed": 0.0}, "fan_generic e2_fan": {"speed": 0.8}, "fan_generic e3_fan": {"speed": 0.0},
         "fan_generic cavity_fan": {"speed": 0.35, "rpm": 2000},
         "temperature_sensor cavity": {"temperature": 34.2},
         "led cavity_led": {"color_data": [[0.0, 0.0, 0.0, 1.0]]},
         "machine_state_manager": {"main_state": 1, "action_code": 0},
         "print_task_config": {"filament_exist": [true, false, true, true],
             "filament_type": ["PLA", "NONE", "PETG", "NONE"], "filament_sub_type": ["SnapSpeed", "NONE", "NONE", "NONE"],
             "filament_vendor": ["Snapmaker", "NONE", "NONE", "NONE"],
             "filament_color_rgba": ["FF0000FF", "FFFFFFFF", "00AE42FF", "FFFFFFFF"]}}
        """
        var all = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any])
        changes(&all)
        return all
    }

    private func set(_ all: inout [String: Any], _ object: String, _ key: String, _ value: Any) {
        var section = all[object] as? [String: Any] ?? [:]
        section[key] = value
        all[object] = section
    }

    private let metadata = MoonrakerReport.Metadata(["estimated_time": 2400, "layer_count": 240])

    func testPrinting() throws {
        var s = try XCTUnwrap(MoonrakerReport.status(from: objects("printing"), metadata: metadata))
        s.fit(to: .snapmakerU1)
        XCTAssertEqual(s.state, .printing)
        XCTAssertEqual(s.jobName, "Benchy_PLA")
        XCTAssertEqual(s.progress, 25)
        XCTAssertEqual(s.layer, 60)
        XCTAssertEqual(s.totalLayers, 240)
        XCTAssertEqual(s.remainingMinutes, 30, "the slicer's 40 minutes less the 10 printed")
        XCTAssertEqual(s.nozzle, Temperature(current: 219.6, target: 220), "the toolhead in use")
        XCTAssertEqual(s.partFan, 80, "that toolhead's own fan")
        XCTAssertEqual(s.auxFan, 35)
        XCTAssertEqual(s.bed.target, 60)
        XCTAssertEqual(s.chamber, 34.2)
        XCTAssertEqual(s.chamberLightOn, true)
        XCTAssertTrue(s.issues.isEmpty)
        XCTAssertFalse(s.controlsLocked)
    }

    func testToolheadsAreFilamentSlots() throws {
        let s = try XCTUnwrap(MoonrakerReport.status(from: objects("printing")))
        let unit = try XCTUnwrap(s.ams.first)
        XCTAssertEqual(unit.kind, .toolheads)
        XCTAssertEqual(unit.spools.map(\.isLoaded), [true, false, true, true])
        XCTAssertEqual(unit.spools.map(\.label), ["1", "2", "3", "4"])
        XCTAssertEqual(unit.spools[0].displayName, "PLA SnapSpeed")
        XCTAssertEqual(unit.spools[0].brand, "Snapmaker")
        XCTAssertFalse(unit.spools[3].displayName.isEmpty, "loaded, but nobody said with what")
        XCTAssertEqual(s.activeSpool?.color, "00AE42FF")
    }

    func testStates() throws {
        func status(_ state: String) throws -> PrinterStatus { try XCTUnwrap(MoonrakerReport.status(from: objects(state))) }
        XCTAssertEqual(try status("standby").state, .idle)
        XCTAssertEqual(try status("standby").jobName, "")
        XCTAssertEqual(try status("paused").state, .paused)
        XCTAssertEqual(try status("complete").state, .finished)
        XCTAssertEqual(try status("complete").progress, 100)
        XCTAssertEqual(try status("cancelled").state, .failed)
        XCTAssertTrue(try status("cancelled").canceled)
        XCTAssertFalse(try status("error").canceled)
        XCTAssertNil(MoonrakerReport.status(from: ["print_stats": [String: Any]()]), "Klipper is still starting")
    }

    func testPreparingUntilTheFirstExtrusion() throws {
        let heating = try objects("printing") {
            self.set(&$0, "print_stats", "print_duration", 0.0)
            self.set(&$0, "heater_bed", "temperature", 30.0)
        }
        XCTAssertEqual(MoonrakerReport.status(from: heating)?.state, .preparing)
        XCTAssertEqual(MoonrakerReport.status(from: heating)?.stageID, 2, "waiting for the bed")
        let leveling = try objects("printing") {
            self.set(&$0, "print_stats", "print_duration", 0.0)
            self.set(&$0, "machine_state_manager", "action_code", 256)
        }
        XCTAssertEqual(MoonrakerReport.status(from: leveling)?.stageID, 1)
    }

    func testRemainingWithoutAnEstimate() {
        XCTAssertEqual(MoonrakerReport.remaining(elapsed: 600, done: 0.25, estimate: nil), 30)
        XCTAssertEqual(MoonrakerReport.remaining(elapsed: 3000, done: 0.5, estimate: 2400), 50, "the estimate ran out")
        XCTAssertEqual(MoonrakerReport.remaining(elapsed: 0, done: 0, estimate: nil), 0)
    }

    func testFaults() throws {
        let runout = try objects("paused") {
            self.set(&$0, "print_stats", "message", "Filament runout\nmore")
            self.set(&$0, "print_stats", "exception", ["id": 523, "index": 1, "code": 0, "level": 2])
        }
        let issue = try XCTUnwrap(MoonrakerReport.status(from: runout)?.issues.first)
        XCTAssertEqual(issue.id, "U1_523_1_0")
        XCTAssertEqual(issue.message, "Filament runout")
        XCTAssertEqual(issue.severity, .serious)
        let stopped = try objects("standby") { self.set(&$0, "webhooks", "state", "shutdown") }
        XCTAssertEqual(MoonrakerReport.status(from: stopped)?.issues.first?.severity, .fatal)
    }

    func testIdentity() throws {
        func product(_ type: String, _ serial: String) -> MoonrakerReport.Product? {
            .init(systemInfo: ["system_info": ["product_info": ["machine_type": type, "serial_number": serial, "device_name": "Shop U1",
                                                                "firmware_version": "1.2.0", "nozzle_diameter": [0.4, 0.4, 0.6, 0.4]] as [String: Any]]])
        }
        let u1 = try XCTUnwrap(product("Snapmaker U1", "22e8abc0000001"))
        XCTAssertTrue(u1.isU1)
        XCTAssertEqual(u1.identity(host: "10.0.0.5"), "U1-22E8ABC0000001")
        XCTAssertEqual(product("Snapmaker U1", "")?.identity(host: "10.0.0.5"), "U1-10-0-0-5")
        XCTAssertNil(MoonrakerReport.Product(systemInfo: ["system_info": ["cpu_info": [String: Any]()]]), "another Klipper printer")
        XCTAssertEqual(MoonrakerReport.status(from: try objects("printing"), product: u1)?.nozzleDiameter, 0.6)

        let config = PrinterConfig(host: "10.0.0.5", serial: u1.identity(host: "10.0.0.5"), name: "Shop U1", modelCode: "SNAPMAKER-U1")
        XCTAssertTrue(config.isMoonraker)
        XCTAssertEqual(config.fullModelName, "Snapmaker U1")
        XCTAssertEqual(config.displaySerial, "22E8ABC0000001")
        XCTAssertEqual(config.endpoint.port, 7125)
        XCTAssertEqual(PrinterModel.named("Snapmaker U1"), .snapmakerU1, "how the widgets look it up")
        let p2s = PrinterConfig(host: "10.0.0.6", serial: "22E8BJ600000001", name: "P2S", modelCode: "N7")
        XCTAssertFalse(p2s.isMoonraker)
        XCTAssertEqual(p2s.endpoint.port, 8883)
        XCTAssertEqual(p2s.fullModelName, "Bambu Lab P2S")
    }

    func testReplies() {
        let whole = Data("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}".utf8)
        XCTAssertEqual(HTTPReply(whole, closed: false)?.body, Data("{}".utf8))
        XCTAssertNil(HTTPReply(whole.dropLast(), closed: true), "cut short")
        XCTAssertNil(HTTPReply(Data("HTTP/1.1 200 OK\r\n\r\n{".utf8), closed: false), "no length: wait for the end")
        XCTAssertEqual(HTTPReply(Data("HTTP/1.0 401 Unauthorized\r\n\r\n".utf8), closed: true)?.status, 401)
        XCTAssertNil(HTTPReply(Data("SSH-2.0-OpenSSH\r\n\r\n".utf8), closed: true))
    }

    func testQueryIsEncoded() {
        XCTAssertTrue(MoonrakerReport.queryPath.contains("&fan_generic%20cavity_fan&"))
        XCTAssertEqual(MoonrakerReport.metadataPath("a b/c&d.gcode"), "/server/files/metadata?filename=a%20b%2Fc%26d.gcode")
    }
}
