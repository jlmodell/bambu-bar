import XCTest

/// The Kobra X as Anycubic's cloud describes it. The shapes follow the payloads the Home Assistant community published;
/// the values are made up.
final class AnycubicCloudTests: XCTestCase {
    private func json(_ text: String) throws -> [String: Any] {
        try XCTUnwrap(JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
    }

    private func printer(busy: Int = 2) throws -> [String: Any] {
        try json("""
        {"id": 12345678, "name": "Kobra", "machine_type": 20030, "model": "Anycubic Kobra X", "device_status": 1, "is_printing": \(busy),
         "parameter": {"curr_hotbed_temp": 59, "curr_nozzle_temp": 214}, "nozzle_diameter": 0.4,
         "version": {"firmware_version": "2.0.2.2"},
         "multi_color_box": [
           {"id": -1, "status": 1, "temp": 0, "humidity": 90, "model_id": 40002, "loaded_slot": 1, "slots": [
             {"index": 0, "sku": "", "type": "PLA", "color": [255, 0, 0], "status": 5, "edit_status": 1, "consumables_percent": 0},
             {"index": 1, "sku": "AHPEBW-102", "type": "PETG", "color": [0, 174, 66], "status": 5, "edit_status": 0, "consumables_percent": 62},
             {"index": 2, "sku": "", "type": "", "color": [0, 0, 0], "status": 4, "edit_status": 1}]},
           {"id": 0, "status": 1, "temp": 31, "humidity": 37, "model_id": 40002, "loaded_slot": -1, "slots": [
             {"index": 0, "sku": "", "type": "PLA", "color": [1, 2, 3], "status": 5, "edit_status": 1}]}]}
        """)
    }

    private func job(_ status: Int, _ more: String = "") throws -> [String: Any] {
        try json("""
        {"id": 777, "printer_id": 12345678, "gcode_name": "Benchy.gcode", "progress": "41", "remain_time": "52", "print_status": \(status),
         "pause": 0, "reason": 0, "settings": "{\\"curr_layer\\": 80, \\"total_layers\\": 200}"\(more)}
        """)
    }

    func testPrinting() throws {
        let details = try json(#"{"temp": {"target_nozzle_temp": 215, "target_hotbed_temp": 60}, "fan_speed_pct": 70}"#)
        var s = AnycubicReport.status(printer: try printer(), job: try job(1), details: details)
        s.fit(to: .anycubicKobraX)
        XCTAssertEqual(s.state, .printing)
        XCTAssertEqual(s.jobName, "Benchy")
        XCTAssertEqual(s.progress, 41, "numbers sent as text")
        XCTAssertEqual(s.remainingMinutes, 52)
        XCTAssertEqual(s.layer, 80)
        XCTAssertEqual(s.totalLayers, 200)
        XCTAssertEqual(s.nozzle, Temperature(current: 214, target: 215))
        XCTAssertEqual(s.bed, Temperature(current: 59, target: 60))
        XCTAssertEqual(s.partFan, 70)
        XCTAssertEqual(s.firmware, "2.0.2.2")
        XCTAssertNil(s.chamberLightOn, "the cloud doesn't say, so there's no switch")
        XCTAssertTrue(s.issues.isEmpty)
    }

    func testSpools() throws {
        let s = AnycubicReport.status(printer: try printer(), job: try job(1))
        XCTAssertEqual(s.ams.map(\.kind), [.rack, .ace])
        XCTAssertEqual(s.ams[0].spools.map(\.isLoaded), [true, true, false])
        XCTAssertEqual(s.ams[0].spools.map(\.label), ["1", "2", "3"])
        XCTAssertEqual(s.ams[0].spools.map(\.remain), [nil, 62, nil], "only a recognised spool has a level")
        XCTAssertNil(s.ams[0].humidity, "the rack has no sensor")
        XCTAssertEqual(s.ams[1].humidity, 37)
        XCTAssertEqual(s.activeSpool?.color, "00AE42FF")
        var single = try printer()
        single["multi_color_box"] = (single["multi_color_box"] as? [Any])?.last
        XCTAssertEqual(AnycubicReport.status(printer: single).ams.count, 1, "a lone unit comes without its list")
    }

    func testStates() throws {
        func state(_ status: Int, busy: Int = 2, _ more: String = "") throws -> PrinterStatus {
            AnycubicReport.status(printer: try printer(busy: busy), job: try job(status, more))
        }
        XCTAssertEqual(AnycubicReport.status(printer: try printer(busy: 1)).state, .idle)
        XCTAssertEqual(try state(2, busy: 1).state, .finished)
        XCTAssertEqual(try state(2, busy: 1).progress, 100)
        XCTAssertEqual(try state(6).state, .preparing)
        XCTAssertEqual(try state(9).stageID, 1)
        XCTAssertEqual(try state(19).state, .printing, "changing filament")
        XCTAssertEqual(try state(19, busy: 1).state, .idle)
        XCTAssertEqual(try state(8).state, .idle, "a code nobody has seen")
        XCTAssertTrue(try state(3, busy: 1).canceled)

        var paused = try job(1)
        paused["pause"] = 1
        XCTAssertEqual(AnycubicReport.status(printer: try printer(), job: paused).state, .paused)
        var failed = try job(3)
        failed["reason"] = "Nozzle heating failed"
        let s = AnycubicReport.status(printer: try printer(), job: failed)
        XCTAssertFalse(s.canceled)
        XCTAssertEqual(s.issues.first?.message, "Nozzle heating failed")
    }

    func testIdentity() throws {
        XCTAssertTrue(AnycubicReport.isKobraX(try printer()))
        XCTAssertFalse(AnycubicReport.isKobraX(["machine_type": 20025, "model": "Anycubic Kobra S1"]))
        let config = PrinterConfig.anycubic(.init(id: 12345678, name: ""))
        XCTAssertTrue(config.isAnycubic)
        XCTAssertFalse(config.isMoonraker)
        XCTAssertFalse(config.isBambu)
        XCTAssertEqual(config.anycubicID, 12345678)
        XCTAssertEqual(config.fullModelName, "Anycubic Kobra X")
        XCTAssertEqual(PrinterModel.named("Anycubic Kobra X"), .anycubicKobraX, "how the widgets look it up")
        XCTAssertTrue(PrinterConfig(host: "", serial: "22E8BJ600000001", name: "", modelCode: "N7").isBambu)
    }

    func testTokens() {
        // {"exp":1700000000}
        let old = "eyJhbGciOiJIUzI1NiJ9.eyJleHAiOjE3MDAwMDAwMDB9.c2ln"
        XCTAssertEqual(AnycubicCloudClient.expiry(of: old), Date(timeIntervalSince1970: 1_700_000_000))
        XCTAssertNil(AnycubicCloudClient.expiry(of: "nonsense"))
        XCTAssertEqual(AnycubicCloudClient.token(inLog: "GET /x?id_token=eyJa.eyJb.c1&y=1\nPOST ?id_token=\(old)&z"), old, "the last one")
        XCTAssertEqual(AnycubicCloudClient.token(inLog: "accessToken = \(old)\n"), old)
        XCTAssertNil(AnycubicCloudClient.token(inLog: "nothing here"))
    }

    func testSignature() {
        let headers = AnycubicCloudClient.headers(nonce: "n", milliseconds: 1)
        XCTAssertEqual(headers["Xx-Signature"], "36bf59776bb809b463d072f95a77b152")
        XCTAssertEqual(headers["Xx-Timestamp"], "1")
    }
}
