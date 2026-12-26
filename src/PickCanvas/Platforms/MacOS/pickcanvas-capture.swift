// PickCanvas macOS 캡처 helper. Mac arm64/x64 컴파일과 비표시 목록 배치는 확인했고 실제 캡처·권한 흐름은 별도 실기가 필요하다.
// 빌드: swiftc -O -o pickcanvas-capture pickcanvas-capture.swift -framework ScreenCaptureKit -framework AppKit
// 앱 번들의 Contents/Helpers/pickcanvas-capture 또는 실행 파일 옆에 둔다. 최종 서명 앱/helper의 TCC 귀속은 실제 Mac에서 확인해야 한다.
// 종료 코드: 0 성공, 10 화면 기록 권한 없음, 11 대상 없음, 12 기타 실패(stderr에 이유), 13 사용자가 취소.
// 좌표는 모두 포인트이고 원점은 주 화면 왼쪽 위(CoreGraphics 전역 좌표)다.
// 영역·창 선택은 앱을 활성화하지 않는 NSPanel(.nonactivatingPanel)로 그리고 Esc는 키 상태 폴링으로 받는다.
// 선택 패널만 임시 key를 받고 원래 전경 앱·편집기 본창을 활성화하지 않는다.
import AppKit
import Darwin
import ImageIO
import ScreenCaptureKit

let frozenProcessStart = mach_continuous_time()

enum FrozenRegionError: Error {
    case invalid(String)
    case cancelled
}

enum FrozenClock {
    static let timebase: mach_timebase_info_data_t = {
        var value = mach_timebase_info_data_t()
        mach_timebase_info(&value)
        return value
    }()
    static func milliseconds(_ start: UInt64, _ end: UInt64) -> Double {
        Double(end >= start ? end - start : 0) * Double(timebase.numer) / Double(timebase.denom) / 1_000_000
    }
}

struct FrozenScreenPlan {
    let displayId: UInt32
    let frame: CGRect  // CoreGraphics 전역 points, 왼쪽 위 원점
    let uiFrame: NSRect
    let width: Int
    let height: Int
    let scale: CGFloat
    let rotation: Double
    var bytes: Int64 { Int64(width) * Int64(height) * 4 }
    // 결과 이미지는 Retina 물리 픽셀 대신 화면 포인트와 1:1인 크기로 내보내.
    var output: FrozenScreenPlan {
        let target = outputScale(scale)
        return target == scale
            ? self
            : FrozenScreenPlan(
                displayId: displayId, frame: frame, uiFrame: uiFrame, width: Int(ceil(frame.width * target)),
                height: Int(ceil(frame.height * target)), scale: target, rotation: rotation)
    }
    var metadata: [String: Any] {
        [
            "displayId": displayId, "frame": ["x": frame.minX, "y": frame.minY, "w": frame.width, "h": frame.height],
            "width": width, "height": height, "scale": scale, "rotation": rotation,
        ]
    }
    func validate() throws {
        guard displayId > 0, [frame.minX, frame.minY, frame.width, frame.height, scale].allSatisfy({ $0.isFinite }),
            frame.width > 0, frame.height > 0, frame.maxX.isFinite, frame.maxY.isFinite,
            abs(frame.minX) <= CGFloat(Int32.max), abs(frame.minY) <= CGFloat(Int32.max),
            scale >= 0.25, scale <= 16, rotation.isFinite, rotation >= 0, rotation < 360,
            width > 0, height > 0, width <= 12000, height <= 12000, bytes <= 128 * 1024 * 1024,
            ceil(frame.width * scale) == CGFloat(width), ceil(frame.height * scale) == CGFloat(height)
        else {
            throw FrozenRegionError.invalid("화면의 원래 픽셀 크기를 확인하지 못했습니다.")
        }
    }
}

func frozenReservation(_ screens: [FrozenScreenPlan]) throws -> (snapshot: Int64, reservation: Int64) {
    guard !screens.isEmpty, screens.count <= 16, Set(screens.map { $0.displayId }).count == screens.count else {
        throw FrozenRegionError.invalid("캡처할 화면 구성이 올바르지 않습니다.")
    }
    var sum: Int64 = 0
    var largest: Int64 = 0
    for screen in screens {
        try screen.validate()
        let added = sum.addingReportingOverflow(screen.bytes)
        guard !added.overflow else { throw FrozenRegionError.invalid("화면 메모리 계산 범위를 초과했습니다.") }
        sum = added.partialValue
        largest = max(largest, screen.bytes)
    }
    let doubled = sum.multipliedReportingOverflow(by: 2)
    let scratch = largest.addingReportingOverflow(8 * 1024 * 1024)
    let total = doubled.partialValue.addingReportingOverflow(scratch.partialValue)
    guard !doubled.overflow, !scratch.overflow, !total.overflow else {
        throw FrozenRegionError.invalid("화면 메모리 계산 범위를 초과했습니다.")
    }
    return (sum, total.partialValue)
}

struct FrozenPixelBox: Equatable {
    let x: Int, y: Int, width: Int, height: Int
    var metadata: [String: Int] { ["x": x, "y": y, "w": width, "h": height] }
    var rawBytes: Int64 { 8 + Int64(width) * Int64(height) * 4 }
}

func frozenPixelBox(_ global: CGRect, plan: FrozenScreenPlan, snapshotId: String, expectedId: String, drawnId: String?)
    throws -> FrozenPixelBox
{
    try plan.validate()
    guard UUID(uuidString: snapshotId) != nil, snapshotId == expectedId, drawnId == snapshotId else {
        throw FrozenRegionError.invalid("선택 화면과 고정 원본의 식별자가 다릅니다.")
    }
    guard [global.minX, global.minY, global.width, global.height].allSatisfy({ $0.isFinite }),
        global.width > 0, global.height > 0, global.minX >= plan.frame.minX, global.minY >= plan.frame.minY,
        global.maxX <= plan.frame.maxX, global.maxY <= plan.frame.maxY
    else {
        throw FrozenRegionError.invalid("선택 영역이 고정 화면의 범위를 벗어났습니다.")
    }
    let x0 = floor((global.minX - plan.frame.minX) * plan.scale)
    let y0 = floor((global.minY - plan.frame.minY) * plan.scale)
    let x1 = ceil((global.maxX - plan.frame.minX) * plan.scale)
    let y1 = ceil((global.maxY - plan.frame.minY) * plan.scale)
    guard x0 >= 0, y0 >= 0, x1 <= CGFloat(plan.width), y1 <= CGFloat(plan.height), x1 > x0, y1 > y0 else {
        throw FrozenRegionError.invalid("선택 영역의 픽셀 좌표가 올바르지 않습니다.")
    }
    return FrozenPixelBox(x: Int(x0), y: Int(y0), width: Int(x1 - x0), height: Int(y1 - y0))
}

// CGContext만 초기화 중 이 저장소를 쓰며 외부에는 가변 포인터를 넘기지 않는다.
// 이후 CGDataProvider와 미리보기는 같은 CFData를 참조하고 IOSurface에는 의존하지 않는다.
final class FrozenPixels {
    let width: Int, height: Int
    private let storage: CFData
    let image: CGImage
    init(copying source: CGImage, width: Int, height: Int) throws {
        guard width > 0, height > 0, width <= 12000, height <= 12000,
            Int64(width) * Int64(height) * 4 <= 128 * 1024 * 1024, source.width == width, source.height == height,
            let data = CFDataCreateMutable(nil, width * height * 4)
        else {
            throw FrozenRegionError.invalid("고정 화면의 픽셀 저장소를 만들지 못했습니다.")
        }
        CFDataSetLength(data, width * height * 4)
        let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!
        let bitmapInfo = CGBitmapInfo.byteOrder32Big.union(
            CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue))
        let drawn: Bool = autoreleasepool {
            guard
                let context = CGContext(
                    data: CFDataGetMutableBytePtr(data), width: width, height: height, bitsPerComponent: 8,
                    bytesPerRow: width * 4, space: colorSpace, bitmapInfo: bitmapInfo.rawValue)
            else { return false }
            context.setBlendMode(.copy)
            context.interpolationQuality = .none
            context.draw(source, in: CGRect(x: 0, y: 0, width: width, height: height))
            return true
        }
        guard drawn, let provider = CGDataProvider(data: data),
            let image = CGImage(
                width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: width * 4,
                space: colorSpace, bitmapInfo: bitmapInfo, provider: provider, decode: nil, shouldInterpolate: false,
                intent: .defaultIntent)
        else {
            throw FrozenRegionError.invalid("고정 화면의 원본 이미지를 만들지 못했습니다.")
        }
        self.width = width
        self.height = height
        storage = data
        self.image = image
    }
    // 결과 크기의 선택 영역만 축소한다. 원본 저장소와 선택 화면은 그대로 둔다.
    func reduced(_ box: FrozenPixelBox, by ratio: CGFloat) throws -> FrozenPixels {
        guard ratio > 1, ratio.isFinite,
            let context = CGContext(
                data: nil, width: box.width, height: box.height, bitsPerComponent: 8, bytesPerRow: box.width * 4,
                space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
        else {
            throw FrozenRegionError.invalid("캡처 결과의 픽셀 저장소를 만들지 못했습니다.")
        }
        let full = CGSize(width: CGFloat(width) / ratio, height: CGFloat(height) / ratio)
        context.setBlendMode(.copy)
        context.interpolationQuality = .high
        context.draw(
            image,
            in: CGRect(
                x: -CGFloat(box.x), y: CGFloat(box.y + box.height) - full.height, width: full.width, height: full.height
            ))
        guard let result = context.makeImage() else { throw FrozenRegionError.invalid("캡처 결과 이미지를 만들지 못했습니다.") }
        return try FrozenPixels(copying: result, width: box.width, height: box.height)
    }
    func withRows(_ box: FrozenPixelBox, _ body: (UnsafeRawBufferPointer) throws -> Void) throws {
        guard box.x >= 0, box.y >= 0, box.width > 0, box.height > 0,
            box.x <= width - box.width, box.y <= height - box.height
        else {
            throw FrozenRegionError.invalid("선택 영역의 픽셀 행이 올바르지 않습니다.")
        }
        guard let base = CFDataGetBytePtr(storage) else { throw FrozenRegionError.invalid("고정 원본을 읽지 못했습니다.") }
        for y in box.y..<(box.y + box.height) {
            try body(UnsafeRawBufferPointer(start: base.advanced(by: (y * width + box.x) * 4), count: box.width * 4))
        }
    }
}

final class FrozenSnapshot {
    let id: String
    let plan: FrozenScreenPlan
    let pixels: FrozenPixels
    let preview: NSImage
    let acquiredStart: UInt64, acquiredReady: UInt64
    init(id: String, plan: FrozenScreenPlan, pixels: FrozenPixels, started: UInt64, ready: UInt64) {
        self.id = id
        self.plan = plan
        self.pixels = pixels
        acquiredStart = started
        acquiredReady = ready
        preview = NSImage(cgImage: pixels.image, size: plan.frame.size)
    }
}

// 부모가 만든0700 디렉터리를 FD로 고정한다. 출력 경로를 따라가거나 기존 파일을 덮지 않는다.
final class FrozenRawOutput {
    let path: String
    private let directoryPath: String, name: String
    private var directory: Int32 = -1
    private var committed = false
    init(_ path: String) throws {
        let url = URL(fileURLWithPath: path)
        guard path.hasPrefix("/"), url.standardizedFileURL.path == path, !url.lastPathComponent.isEmpty else {
            throw FrozenRegionError.invalid("캡처 출력 경로가 올바르지 않습니다.")
        }
        self.path = path
        directoryPath = url.deletingLastPathComponent().path
        name = url.lastPathComponent
        let fd = Darwin.open(directoryPath, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
        var status = stat()
        guard fd >= 0 else { throw FrozenRegionError.invalid("캡처 전용 출력 폴더를 열지 못했습니다.") }
        guard fstat(fd, &status) == 0, status.st_uid == getuid(), (status.st_mode & S_IFMT) == S_IFDIR,
            status.st_mode & 0o777 == 0o700
        else {
            Darwin.close(fd)
            throw FrozenRegionError.invalid("캡처 출력 폴더는 현재 사용자 소유의0700 전용 폴더여야 합니다.")
        }
        directory = fd
        do { try validateDestination() } catch {
            Darwin.close(fd)
            directory = -1
            throw error
        }
    }
    deinit { if directory >= 0 { Darwin.close(directory) } }
    private func validateDestination() throws {
        var opened = stat()
        var current = stat()
        var existing = stat()
        guard fstat(directory, &opened) == 0, lstat(directoryPath, &current) == 0,
            current.st_dev == opened.st_dev, current.st_ino == opened.st_ino,
            current.st_uid == getuid(), current.st_mode & S_IFMT == S_IFDIR, current.st_mode & 0o777 == 0o700,
            fstatat(directory, name, &existing, AT_SYMLINK_NOFOLLOW) == -1, errno == ENOENT
        else {
            throw FrozenRegionError.invalid("캡처 출력 위치가 변경됐거나 이미 존재합니다.")
        }
    }
    private func writeAll(_ fd: Int32, _ bytes: UnsafeRawBufferPointer) throws {
        var offset = 0
        while offset < bytes.count {
            let written = Darwin.write(fd, bytes.baseAddress!.advanced(by: offset), bytes.count - offset)
            if written < 0 && errno == EINTR { continue }
            guard written > 0 else { throw FrozenRegionError.invalid("캡처 원본 파일을 쓰지 못했습니다.") }
            offset += written
        }
    }
    func write(_ pixels: FrozenPixels, box: FrozenPixelBox) throws {
        try validateDestination()
        let temporary = ".pickcanvas-\(UUID().uuidString).tmp"
        let fd = openat(directory, temporary, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, mode_t(0o600))
        guard fd >= 0 else { throw FrozenRegionError.invalid("캡처 임시 원본 파일을 만들지 못했습니다.") }
        var closed = false
        defer {
            if !closed { Darwin.close(fd) }
            unlinkat(directory, temporary, 0)
        }
        var status = stat()
        guard fstat(fd, &status) == 0, status.st_uid == getuid(), status.st_nlink == 1,
            status.st_mode & S_IFMT == S_IFREG, fchmod(fd, 0o600) == 0
        else {
            throw FrozenRegionError.invalid("캡처 임시 원본 파일의 소유권을 확인하지 못했습니다.")
        }
        let header = [Int32(box.width).littleEndian, Int32(box.height).littleEndian]
        try header.withUnsafeBytes { try writeAll(fd, $0) }
        try pixels.withRows(box) { try writeAll(fd, $0) }
        guard fstat(fd, &status) == 0, status.st_size == box.rawBytes else {
            throw FrozenRegionError.invalid("캡처 원본 파일의 길이가 다릅니다.")
        }
        let result = Darwin.close(fd)
        closed = true
        guard result == 0 else { throw FrozenRegionError.invalid("캡처 원본 파일을 완료하지 못했습니다.") }
        try validateDestination()
        guard renameatx_np(directory, temporary, directory, name, UInt32(RENAME_EXCL)) == 0 else {
            throw FrozenRegionError.invalid("캡처 원본 파일을 원자적으로 완료하지 못했습니다.")
        }
        committed = true
    }
    func discard() {
        if committed {
            unlinkat(directory, name, 0)
            committed = false
        }
    }
}

// 자체 CGImage/전용 임시 raw만 사용한다. NSApplication·NSImage·화면·보드에는 접근하지 않는다.
func frozenRegionGate() -> Never {
    var checks: [[String: Any]] = []
    func record(_ name: String, _ pass: Bool) { checks.append(["name": name, "pass": pass]) }
    func rejects(_ action: () throws -> Void) -> Bool {
        do {
            try action()
            return false
        } catch { return true }
    }
    do {
        let id = UUID().uuidString
        let width = 8
        let height = 6
        let mutable = CFDataCreateMutable(nil, width * height * 4)!
        CFDataSetLength(mutable, width * height * 4)
        let pointer = CFDataGetMutableBytePtr(mutable)!
        var original = [UInt8](repeating: 0, count: width * height * 4)
        for y in 0..<height {
            for x in 0..<width {
                let i = (y * width + x) * 4
                original[i] = UInt8(x * 11)
                original[i + 1] = UInt8(y * 17)
                original[i + 2] = UInt8(x + y)
                original[i + 3] = 128
            }
        }
        original.withUnsafeBytes {
            pointer.update(from: $0.bindMemory(to: UInt8.self).baseAddress!, count: original.count)
        }
        let source = CGImage(
            width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: width * 4,
            space: CGColorSpace(name: CGColorSpace.sRGB)!,
            bitmapInfo: [.byteOrder32Big, CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue)],
            provider: CGDataProvider(data: mutable)!, decode: nil, shouldInterpolate: false, intent: .defaultIntent)!
        let owned = try FrozenPixels(copying: source, width: width, height: height)
        pointer.initialize(repeating: 0xFF, count: original.count)
        let full = FrozenPixelBox(x: 0, y: 0, width: width, height: height)
        var actual = [UInt8]()
        try owned.withRows(full) { actual.append(contentsOf: $0) }
        let imageRoundTrip = try FrozenPixels(copying: owned.image, width: width, height: height)
        var imagePixels = [UInt8]()
        try imageRoundTrip.withRows(full) { imagePixels.append(contentsOf: $0) }
        record("fixed-source-after-scene-change", actual == original && imagePixels == original)
        let plan = FrozenScreenPlan(
            displayId: 1, frame: CGRect(x: -100, y: -50, width: 4, height: 3), uiFrame: .zero,
            width: width, height: height, scale: 2, rotation: 0)
        let box = try frozenPixelBox(
            CGRect(x: -99, y: -49.5, width: 1.5, height: 1), plan: plan, snapshotId: id, expectedId: id, drawnId: id)
        var cropped = [UInt8]()
        try owned.withRows(box) { cropped.append(contentsOf: $0) }
        let expected =
            Array(original[(1 * width + 2) * 4..<(1 * width + 5) * 4])
            + Array(original[(2 * width + 2) * 4..<(2 * width + 5) * 4])
        record("original-pixel-crop", box == FrozenPixelBox(x: 2, y: 1, width: 3, height: 2) && cropped == expected)
        let fractional = try frozenPixelBox(
            CGRect(x: -99.75, y: -49.75, width: 0.5, height: 0.5), plan: plan, snapshotId: id, expectedId: id,
            drawnId: id)
        record("retina-fractional-edges", fractional == FrozenPixelBox(x: 0, y: 0, width: 2, height: 2))
        let last = try frozenPixelBox(
            CGRect(x: -96.5, y: -47.5, width: 0.5, height: 0.5), plan: plan, snapshotId: id, expectedId: id, drawnId: id
        )
        record("negative-origin", last == FrozenPixelBox(x: 7, y: 5, width: 1, height: 1))
        record(
            "snapshot-identity",
            rejects {
                _ = try frozenPixelBox(
                    plan.frame, plan: plan, snapshotId: id, expectedId: UUID().uuidString, drawnId: id)
            }
                && rejects {
                    _ = try frozenPixelBox(plan.frame, plan: plan, snapshotId: id, expectedId: id, drawnId: nil)
                })
        record(
            "invalid-crop-rejected",
            rejects {
                _ = try frozenPixelBox(
                    CGRect(x: -101, y: -50, width: 1, height: 1), plan: plan, snapshotId: id, expectedId: id,
                    drawnId: id)
            }
                && rejects { _ = try frozenPixelBox(.zero, plan: plan, snapshotId: id, expectedId: id, drawnId: id) }
                && rejects { try owned.withRows(FrozenPixelBox(x: 7, y: 5, width: 2, height: 1)) { _ in } })
        let fiveK = (1...3).map {
            FrozenScreenPlan(
                displayId: UInt32($0), frame: CGRect(x: ($0 - 1) * 2560, y: 0, width: 2560, height: 1440),
                uiFrame: .zero, width: 5120, height: 2880, scale: 2, rotation: 0)
        }
        let reservation = try frozenReservation(fiveK)
        let admission: [String: Any] = [
            "schema": 1, "status": "admitted", "nonce": "gate", "snapshotId": id,
            "reservationBytes": reservation.reservation,
        ]
        let admissionData = try JSONSerialization.data(withJSONObject: admission)
        try frozenAdmissionReply(admissionData, nonce: "gate", snapshotId: id, reservation: reservation.reservation)
        var refused = admission
        refused["reservationBytes"] = -1
        let refusedData = try JSONSerialization.data(withJSONObject: refused)
        let tooLarge = FrozenScreenPlan(
            displayId: 1, frame: CGRect(x: 0, y: 0, width: 12000, height: 12000), uiFrame: .zero, width: 12000,
            height: 12000, scale: 1, rotation: 0)
        record(
            "reservation-bounds",
            reservation.snapshot == 176_947_200 && reservation.reservation == 421_265_408
                && rejects { _ = try frozenReservation([]) }
                && rejects { _ = try frozenReservation(Array(repeating: plan, count: 17)) }
                && rejects { _ = try frozenReservation([tooLarge]) }
                && rejects {
                    try frozenAdmissionReply(
                        refusedData, nonce: "gate", snapshotId: id, reservation: reservation.reservation)
                }
                && rejects {
                    try frozenAdmissionReply(
                        admissionData, nonce: "stale", snapshotId: id, reservation: reservation.reservation)
                }
                && rejects { _ = try FrozenPixels(copying: source, width: 7, height: 6) })
        let folder = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent(
            "pickcanvas-freeze-\(UUID().uuidString)")
        try FileManager.default.createDirectory(
            at: folder, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: folder) }
        let path = folder.appendingPathComponent("result.raw").path
        let output = try FrozenRawOutput(path)
        try output.write(owned, box: box)
        let data = try Data(contentsOf: URL(fileURLWithPath: path))
        var status = stat()
        let mode = lstat(path, &status) == 0 && status.st_mode & 0o777 == 0o600
        let link = folder.appendingPathComponent("link.raw").path
        guard symlink("result.raw", link) == 0 else { throw FrozenRegionError.invalid("검사용 심볼릭 링크를 만들지 못했습니다.") }
        record(
            "raw-roundtrip",
            data.count == Int(box.rawBytes) && Array(data.prefix(8)) == [3, 0, 0, 0, 2, 0, 0, 0]
                && Array(data.dropFirst(8)) == expected && mode
                && rejects { _ = try FrozenRawOutput(link) }
                && rejects { _ = try FrozenRawOutput(path) })
    } catch {
        FileHandle.standardError.write(Data("고정 원본 검사 실패: \(error)\n".utf8))
    }
    let ok = checks.count == 8 && checks.allSatisfy { $0["pass"] as? Bool == true }
    json([
        "schema": 1, "contract": "mac-region-freeze-v1", "status": ok ? "pass" : "fail",
        "nonce": option("--nonce") ?? "", "checks": checks,
    ])
    exit(ok ? 0 : 12)
}

func fail(_ code: Int32, _ message: String) -> Never {
    FileHandle.standardError.write((message + "\n").data(using: .utf8)!)
    exit(code)
}

let args = Array(CommandLine.arguments.dropFirst())
func option(_ name: String) -> String? {
    guard let i = args.firstIndex(of: name), i + 1 < args.count else { return nil }
    return args[i + 1]
}

func json(_ value: Any) {
    let data = try! JSONSerialization.data(withJSONObject: value)
    FileHandle.standardOutput.write(data)
}

func readImageInput() -> Data {
    var data = Data()
    do {
        while let chunk = try FileHandle.standardInput.read(upToCount: 64 * 1024), !chunk.isEmpty {
            guard data.count + chunk.count <= 300 * 1024 * 1024 else { fail(12, "이미지 파일 크기가 300 MiB 제한을 초과했습니다.") }
            data.append(chunk)
        }
    } catch { fail(12, "이미지 입력을 읽지 못했습니다.") }
    return data
}

// 첨부 용량을 줄이기 위해 결과는 최대 1배(포인트당 1픽셀)로 제한한다.
func outputScale(_ scale: CGFloat) -> CGFloat { min(1, scale) }

// 호출자가 정한 배율로 크기를 계산한다. 고정 원본은 캡처 필터의 실제 픽셀 배율, 결과는 outputScale을 쓴다.
func capturePlan(size: CGSize, scale: CGFloat, region: CGRect? = nil) throws -> (
    sourceRect: CGRect, width: Int, height: Int
) {
    func invalid(_ message: String) -> NSError {
        NSError(domain: "PickCanvas", code: 12, userInfo: [NSLocalizedDescriptionKey: message])
    }
    guard size.width.isFinite, size.height.isFinite, size.width > 0, size.height > 0,
        scale.isFinite, scale >= 0.25, scale <= 16
    else { throw invalid("캡처할 화면의 크기를 확인할 수 없습니다.") }
    let bounds = CGRect(origin: .zero, size: size)
    let source = region ?? CGRect(origin: .zero, size: size)
    guard [source.minX, source.minY, source.width, source.height].allSatisfy({ $0.isFinite }),
        source.width > 0, source.height > 0
    else { throw invalid("캡처할 영역을 다시 선택하십시오.") }
    let clipped = source.intersection(bounds)
    guard !clipped.isNull, !clipped.isEmpty else { throw invalid("선택 영역이 화면의 범위를 벗어났습니다.") }
    let x0 = floor(clipped.minX * scale)
    let y0 = floor(clipped.minY * scale)
    let x1 = ceil(clipped.maxX * scale)
    let y1 = ceil(clipped.maxY * scale)
    guard x1 - x0 <= 12000, y1 - y0 <= 12000 else { throw invalid("캡처 크기가 제한을 초과했습니다.") }
    let width = Int(x1 - x0)
    let height = Int(y1 - y0)
    guard width * height * 4 <= 128 * 1024 * 1024 else { throw invalid("캡처 크기가 제한을 초과했습니다.") }
    return (
        CGRect(x: x0 / scale, y: y0 / scale, width: CGFloat(width) / scale, height: CGFloat(height) / scale), width,
        height
    )
}

func displayBounds() -> CGRect {
    var ids = [CGDirectDisplayID](repeating: 0, count: 16)
    var count: UInt32 = 0
    CGGetActiveDisplayList(16, &ids, &count)
    return ids.prefix(Int(count)).reduce(CGRect.null) { $0.union(CGDisplayBounds($1)) }
}

func requirePermission() {
    if !CGPreflightScreenCaptureAccess() {
        _ = CGRequestScreenCaptureAccess()
        fail(10, "화면 기록 권한이 없습니다.")
    }
}

// 이벤트 루프를 돌리는 명령 실행기. 액세서리 정책이라 Dock 아이콘도 앱 전환도 만들지 않는다.
func run(_ body: @escaping () async throws -> Void) -> Never {
    NSApplication.shared.setActivationPolicy(.accessory)
    Task {
        do {
            try await body()
            exit(0)
        } catch let error as NSError {
            if error.domain == SCStreamErrorDomain && error.code == SCStreamError.Code.userDeclined.rawValue {
                fail(10, "화면 기록 권한이 없습니다.")
            }
            if error.domain == SCStreamErrorDomain
                && [
                    SCStreamError.Code.noWindowList.rawValue, SCStreamError.Code.noDisplayList.rawValue,
                    SCStreamError.Code.noCaptureSource.rawValue,
                ].contains(error.code)
            {
                fail(11, "캡처할 대상이 없습니다.")
            }
            fail(12, "\(error.domain) (\(error.code)): \(error.localizedDescription)")
        }
    }
    NSApplication.shared.run()
    exit(0)
}

// MARK: 비활성 선택 패널

final class PassivePanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

// 선택 패널만 임시 key를 받는다. nonactivatingPanel은 기존 전경 앱과 편집기 창을 활성화하지 않는다.
final class RegionPanel: NSPanel {
    var priorCursor: NSCursor?
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
    override func becomeKey() {
        super.becomeKey()
        // AppKit의 key 전환 처리가 끝난 다음 적용한다. 동기 set은 전환 중 기본 커서로 덮일 수 있다.
        DispatchQueue.main.async { [weak self] in
            guard let self = self, self.isVisible, self.isKeyWindow else { return }
            (self.contentView as? RegionView)?.applyCaptureCursor()
        }
    }
}

// 비활성 key 획득은 WindowServer의 커서 게시 완료가 아니다. 선택 중에만 커서를 유지한다.
var regionCursorLease: RegionCursorLease?
final class RegionCursorLease {
    enum Observation { case waiting, ready, cancelled, expired }
    static let preparationLimit = 2.0
    let panels: [RegionPanel]
    let foreground = NSWorkspace.shared.frontmostApplication?.processIdentifier
    weak var dragOwner: RegionView?
    private(set) weak var activePanel: RegionPanel?
    private var timer: Timer?
    private var mismatchSince: Double?
    private var pendingCompletion: (() -> Void)?
    private var completionMonitor: Any?
    private var completionScheduled = false
    private let completionToken = Int.random(in: 1...Int.max)
    private(set) var updates = 0
    private(set) var published = false
    private(set) var startedAt = ProcessInfo.processInfo.systemUptime
    private(set) var firstAttemptAt: Double?
    private(set) var readyAt: Double?
    var extraValidation: (() -> Bool)?
    var didPublish: (() -> Void)?
    var completionPending: Bool { pendingCompletion != nil }
    init(_ panels: [RegionPanel]) { self.panels = panels }
    func start() {
        guard timer == nil else { return }
        let timer = Timer(timeInterval: 0.03, repeats: true) { [weak self] timer in
            guard let self = self, regionCursorLease === self else {
                timer.invalidate()
                return
            }
            self.update()
        }
        self.timer = timer
        RunLoop.main.add(timer, forMode: .common)
    }
    func stop() {
        timer?.invalidate()
        timer = nil
        dragOwner = nil
        pendingCompletion = nil
        completionScheduled = false
        if let monitor = completionMonitor {
            NSEvent.removeMonitor(monitor)
            completionMonitor = nil
        }
        extraValidation = nil
        didPublish = nil
    }
    func completeWhenReady(_ completion: @escaping () -> Void) {
        guard regionCursorLease === self else { return }
        guard sessionCanContinue() else {
            cancel()
            return
        }
        guard pendingCompletion == nil else { return }
        pendingCompletion = completion
        if published { scheduleCompletion() }
    }
    func scheduleCompletion() {
        guard regionCursorLease === self, pendingCompletion != nil, !completionScheduled else { return }
        guard sessionCanContinue() else {
            cancel()
            return
        }
        let subtype: Int16 = 0x5043
        completionScheduled = true
        completionMonitor = NSEvent.addLocalMonitorForEvents(matching: .applicationDefined) { [weak self] event in
            guard let self = self, event.subtype.rawValue == subtype, event.data1 == self.completionToken else {
                return event
            }
            guard self.completionScheduled else { return nil }
            self.completionScheduled = false
            if let monitor = self.completionMonitor {
                NSEvent.removeMonitor(monitor)
                self.completionMonitor = nil
            }
            guard regionCursorLease === self else { return nil }
            guard self.sessionCanContinue() else {
                self.cancel()
                return nil
            }
            if self.published {
                let completion = self.pendingCompletion
                self.pendingCompletion = nil
                completion?()
            }
            return nil
        }
        guard completionMonitor != nil,
            let event = NSEvent.otherEvent(
                with: .applicationDefined, location: .zero, modifierFlags: [],
                timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: 0, context: nil, subtype: subtype,
                data1: completionToken, data2: 0)
        else {
            dismissRegionPanels(panels)
            fail(12, "영역 선택 완료를 처리하지 못했습니다. 다시 시도하십시오.")
        }
        // 현재 커서 검사 중 들어온 keyDown이 먼저 처리되도록 큐 뒤에 완료 표식을 넣는다.
        NSApplication.shared.postEvent(event, atStart: false)
    }
    func handoff(to target: RegionPanel) -> Bool {
        guard sessionCanContinue(), dragOwner == nil, pendingCompletion == nil,
            target.isVisible, panels.contains(where: { $0 === target })
        else { return false }
        if activePanel === target && target.isKeyWindow { return true }
        firstAttemptAt = nil
        readyAt = nil
        published = false
        mismatchSince = nil
        target.makeKey()
        target.makeFirstResponder(target.contentView)
        guard target.isVisible && target.isKeyWindow else { return false }
        activePanel = target
        return true
    }
    private func sessionCanContinue() -> Bool {
        guard regionCursorLease === self,
            let key = panels.first(where: { $0.isVisible && $0.isKeyWindow }),
            foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier,
            (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool != true,
            !CGEventSource.keyState(.combinedSessionState, key: 53), extraValidation?() != false
        else { return false }
        return regionCursorLease === self && key.isVisible && key.isKeyWindow
            && (dragOwner == nil || dragOwner?.window === key)
    }
    func requestCursor() -> Bool {
        guard sessionCanContinue(),
            panels.allSatisfy({ !$0.isVisible || ($0.contentView as? RegionView)?.cursorFrameReady == true })
        else { return false }
        if firstAttemptAt == nil { firstAttemptAt = ProcessInfo.processInfo.systemUptime }
        RegionView.captureCursor.set()
        updates += 1
        return true
    }
    func observationStatus(custom: Bool, checkedAt: Double) -> Observation {
        guard sessionCanContinue() else { return .cancelled }
        guard let first = firstAttemptAt else { return .waiting }
        let confirmedAt = max(checkedAt, ProcessInfo.processInfo.systemUptime)
        if !published && confirmedAt - first > Self.preparationLimit { return .expired }
        if custom {
            if !published { readyAt = confirmedAt }
            published = true
            mismatchSince = nil
            return .ready
        }
        if published {
            if mismatchSince == nil { mismatchSince = confirmedAt }
            if confirmedAt - mismatchSince! >= 0.75 { return .expired }
        }
        return .waiting
    }
    func owns(_ view: RegionView) -> Bool {
        regionCursorLease === self && panels.contains(where: { $0 === view.window && $0.isVisible })
            && panels.contains(where: { $0.isVisible && $0.isKeyWindow })
            && foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier
            && (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool != true
    }
    private func timedOut() -> Never {
        if args.contains("--trace-region") {
            let detail: [String: Any] = [
                "phase": published ? "maintain" : "prepare", "updates": updates,
                "elapsedMs": (ProcessInfo.processInfo.systemUptime - startedAt) * 1000,
                "readyMs": readyAt.map { ($0 - startedAt) * 1000 } ?? -1,
            ]
            if let data = try? JSONSerialization.data(withJSONObject: detail) {
                FileHandle.standardError.write(data)
                FileHandle.standardError.write(Data([10]))
            }
        }
        dismissRegionPanels(panels)
        fail(12, "영역 선택 커서를 표시하지 못했습니다. 다시 시도하십시오.")
    }
    func update() {
        guard regionCursorLease === self, timer != nil else { return }
        guard sessionCanContinue(), let panel = panels.first(where: { $0.isVisible && $0.isKeyWindow }) else {
            cancel()
            return
        }
        if let owner = dragOwner {
            guard owner.window === panel else {
                cancel()
                return
            }
        } else {
            guard let target = panels.first(where: { NSMouseInRect(NSEvent.mouseLocation, $0.frame, false) }) else {
                mismatchSince = nil
                return
            }
            if target !== activePanel {
                guard handoff(to: target) else {
                    cancel()
                    return
                }
            }
        }
        guard panels.allSatisfy({ !$0.isVisible || ($0.contentView as? RegionView)?.cursorFrameReady == true }) else {
            return
        }
        // 외부 key 상실은 위에서 취소한다. 선택 세션 내부 화면 전환만 허용하고 포인터는 이동하지 않는다.
        guard requestCursor() else {
            cancel()
            return
        }
        let observed = NSCursor.currentSystem
        let appearance = captureCursorAppearance(observed)
        let wasPublished = published
        switch observationStatus(custom: appearance.custom, checkedAt: ProcessInfo.processInfo.systemUptime) {
        case .ready:
            if !wasPublished {
                didPublish?()
                panels.forEach { panel in
                    guard let view = panel.contentView else { return }
                    view.setNeedsDisplay(
                        NSRect(
                            x: 0, y: max(0, view.bounds.height - 80), width: view.bounds.width,
                            height: min(80, view.bounds.height)))
                }
            }
            if pendingCompletion != nil { scheduleCompletion() }
        case .cancelled: cancel()
        case .expired: timedOut()
        case .waiting: break
        }
    }
    private func cancel() { if regionCursorLease === self { (panels.first?.contentView as? RegionView)?.finish?(nil) } }
}

var escapeTimer: Timer?
func watchEscape(_ onEscape: @escaping () -> Void) {
    // 키 이벤트를 받지 않고 현재 Esc 키 상태만 본다(입력 감시 권한 불필요). 29ms 간격.
    escapeTimer = Timer(timeInterval: 0.03, repeats: true) { _ in
        let locked = (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool == true
        if locked || CGEventSource.keyState(.combinedSessionState, key: 53) { onEscape() }
    }
    RunLoop.main.add(escapeTimer!, forMode: .common)
}

// AppKit 전역 좌표(왼쪽 아래 원점) → CoreGraphics 전역 좌표(왼쪽 위 원점).
func topLeftRect(_ r: NSRect) -> CGRect {
    let primaryHeight = NSScreen.screens.first?.frame.height ?? r.maxY
    return CGRect(x: r.minX, y: primaryHeight - r.maxY, width: r.width, height: r.height)
}

final class RegionView: NSView {
    private(set) var hasRendered = false
    private(set) var renderedSnapshotId: String?
    var frozenSnapshot: FrozenSnapshot? {
        didSet {
            hasRendered = false
            renderedSnapshotId = nil
            needsDisplay = true
        }
    }
    var didDrawSnapshot: ((String) -> Void)?
    var didHandleMouseUp: ((NSEvent) -> Void)?
    var cursorFrameReady: Bool { hasRendered && (frozenSnapshot == nil || renderedSnapshotId == frozenSnapshot?.id) }
    var start: NSPoint?
    var current: NSPoint?
    var pixelScale: CGFloat = 1
    var finish: ((NSRect?) -> Void)?
    private var tracking: NSTrackingArea?
    private static let mint = NSColor(srgbRed: 142 / 255, green: 226 / 255, blue: 206 / 255, alpha: 1)
    static let captureCursor: NSCursor = {
        let image = NSImage(size: NSSize(width: 36, height: 36), flipped: false) { _ in
            for (color, width) in [
                (NSColor(srgbRed: 13 / 255, green: 20 / 255, blue: 24 / 255, alpha: 0.85), CGFloat(3)),
                (mint, CGFloat(1)),
            ] {
                color.setStroke()
                let path = NSBezierPath()
                path.lineWidth = width
                for (a, b) in [
                    (NSPoint(x: 1, y: 18), NSPoint(x: 13, y: 18)), (NSPoint(x: 23, y: 18), NSPoint(x: 35, y: 18)),
                    (NSPoint(x: 18, y: 1), NSPoint(x: 18, y: 13)), (NSPoint(x: 18, y: 23), NSPoint(x: 18, y: 35)),
                ] {
                    path.move(to: a)
                    path.line(to: b)
                }
                path.stroke()
            }
            NSColor.white.setFill()
            NSBezierPath(ovalIn: NSRect(x: 16.5, y: 16.5, width: 3, height: 3)).fill()
            return true
        }
        return NSCursor(image: image, hotSpot: NSPoint(x: 18, y: 18))
    }()
    private var selectionActive: Bool { regionCursorLease?.owns(self) == true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override var acceptsFirstResponder: Bool { true }
    override var needsPanelToBecomeKey: Bool { true }
    func applyCaptureCursor() {
        guard selectionActive else { return }
        if let owner = regionCursorLease?.dragOwner, owner !== self { return }
        if regionCursorLease?.dragOwner == nil {
            guard let panel = window as? RegionPanel, NSMouseInRect(NSEvent.mouseLocation, panel.frame, false),
                regionCursorLease?.handoff(to: panel) == true
            else { return }
        }
        regionCursorLease?.update()
    }
    override func resetCursorRects() { if selectionActive { addCursorRect(bounds, cursor: Self.captureCursor) } }
    override func updateTrackingAreas() {
        if let tracking = tracking { removeTrackingArea(tracking) }
        // activeAlways와 cursorUpdate를 함께 쓰면 AppKit이 cursorUpdate를 보내지 않는다.
        let area = NSTrackingArea(
            rect: .zero,
            options: [
                .activeInKeyWindow, .inVisibleRect, .mouseMoved, .mouseEnteredAndExited, .cursorUpdate,
                .enabledDuringMouseDrag,
            ], owner: self)
        tracking = area
        addTrackingArea(area)
        super.updateTrackingAreas()
    }
    override func cursorUpdate(with event: NSEvent) { applyCaptureCursor() }
    override func mouseEntered(with event: NSEvent) { applyCaptureCursor() }
    override func mouseMoved(with event: NSEvent) { applyCaptureCursor() }
    override func keyDown(with event: NSEvent) {
        guard selectionActive else { return }
        if event.keyCode == 53 { finish?(nil) } else { super.keyDown(with: event) }
    }
    func bounded(_ point: NSPoint) -> NSPoint {
        NSPoint(x: min(bounds.maxX, max(bounds.minX, point.x)), y: min(bounds.maxY, max(bounds.minY, point.y)))
    }
    var selection: NSRect? {
        guard let start = start, let current = current else { return nil }
        return NSRect(
            x: min(start.x, current.x), y: min(start.y, current.y), width: abs(start.x - current.x),
            height: abs(start.y - current.y)
        ).intersection(bounds)
    }
    override func mouseDown(with event: NSEvent) {
        guard selectionActive, regionCursorLease?.completionPending == false else { return }
        guard let window = window, NSMouseInRect(NSEvent.mouseLocation, window.frame, false) else { return }
        guard let panel = window as? RegionPanel, regionCursorLease?.handoff(to: panel) == true else { return }
        if let owner = regionCursorLease?.dragOwner, owner !== self { return }
        regionCursorLease?.dragOwner = self
        start = bounded(convert(event.locationInWindow, from: nil))
        current = start
        applyCaptureCursor()
        needsDisplay = true
    }
    override func mouseDragged(with event: NSEvent) {
        guard selectionActive, regionCursorLease?.dragOwner === self, regionCursorLease?.completionPending == false
        else { return }
        current = bounded(convert(event.locationInWindow, from: nil))
        applyCaptureCursor()
        needsDisplay = true
    }
    override func mouseUp(with event: NSEvent) {
        guard selectionActive, regionCursorLease?.dragOwner === self, regionCursorLease?.completionPending == false
        else { return }
        didHandleMouseUp?(event)
        current = bounded(convert(event.locationInWindow, from: nil))
        guard let r = selection, let window = window else {
            finish?(nil)
            return
        }
        guard r.width >= 1 && r.height >= 1 else {
            finish?(nil)
            return
        }
        let selected = window.convertToScreen(convert(r, to: nil))
        regionCursorLease?.completeWhenReady { [weak self] in self?.finish?(selected) }
    }
    func badgeFrame(_ text: String, at point: NSPoint) -> NSRect {
        let size = (text as NSString).size(withAttributes: [.font: NSFont.systemFont(ofSize: 12, weight: .semibold)])
        let width = min(size.width + 24, max(0, bounds.width - 8))
        let height = size.height + 16
        return NSRect(
            x: max(4, min(point.x, bounds.maxX - width - 4)), y: max(4, min(point.y, bounds.maxY - height - 4)),
            width: width, height: height)
    }
    private func badge(_ text: String, at point: NSPoint, avoiding: NSRect? = nil) {
        let r = badgeFrame(text, at: point)
        let path = NSBezierPath(roundedRect: r, xRadius: 7, yRadius: 7)
        if let avoiding = avoiding, r.intersects(avoiding) { return }
        NSColor(srgbRed: 36 / 255, green: 45 / 255, blue: 48 / 255, alpha: 232 / 255).setFill()
        path.fill()
        Self.mint.withAlphaComponent(0.4).setStroke()
        path.lineWidth = 1
        path.stroke()
        let style = NSMutableParagraphStyle()
        style.lineBreakMode = .byTruncatingTail
        (text as NSString).draw(
            in: r.insetBy(dx: 12, dy: 8),
            withAttributes: [
                .font: NSFont.systemFont(ofSize: 12, weight: .semibold), .foregroundColor: NSColor.white,
                .paragraphStyle: style,
            ])
    }
    override func draw(_ dirtyRect: NSRect) {
        defer {
            hasRendered = true
            if let id = renderedSnapshotId { didDrawSnapshot?(id) }
        }
        if let snapshot = frozenSnapshot {
            snapshot.preview.draw(
                in: bounds, from: .zero, operation: .copy, fraction: 1, respectFlipped: false,
                hints: [.interpolation: NSImageInterpolation.none])
            renderedSnapshotId = snapshot.id
        }
        let hint = regionCursorLease?.published == true ? "영역을 드래그하십시오   ·   Esc 취소" : "캡처를 준비하고 있습니다   ·   Esc 취소"
        let hintSize = badgeFrame(hint, at: .zero).size
        let hintAt = NSPoint(x: (bounds.width - hintSize.width) / 2, y: bounds.maxY - hintSize.height - 18)
        NSColor(srgbRed: 10 / 255, green: 15 / 255, blue: 18 / 255, alpha: 112 / 255).setFill()
        if let r = selection, r.width > 0, r.height > 0 {
            NSRect(x: 0, y: 0, width: bounds.width, height: r.minY).fill()
            NSRect(x: 0, y: r.maxY, width: bounds.width, height: max(0, bounds.maxY - r.maxY)).fill()
            NSRect(x: 0, y: r.minY, width: r.minX, height: r.height).fill()
            NSRect(x: r.maxX, y: r.minY, width: max(0, bounds.maxX - r.maxX), height: r.height).fill()
            Self.mint.withAlphaComponent(9 / 255).setFill()
            r.fill()
            let outline = NSBezierPath(rect: r)
            outline.lineWidth = 4
            NSColor(srgbRed: 21 / 255, green: 29 / 255, blue: 32 / 255, alpha: 1).setStroke()
            outline.stroke()
            Self.mint.setStroke()
            outline.lineWidth = 1.5
            outline.stroke()
            let corner = min(14, min(r.width, r.height) / 2)
            let brackets = NSBezierPath()
            brackets.lineWidth = 2.5
            for p in [
                NSPoint(x: r.minX, y: r.minY), NSPoint(x: r.maxX, y: r.minY), NSPoint(x: r.minX, y: r.maxY),
                NSPoint(x: r.maxX, y: r.maxY),
            ] {
                brackets.move(to: NSPoint(x: p.x + (p.x == r.minX ? corner : -corner), y: p.y))
                brackets.line(to: p)
                brackets.line(to: NSPoint(x: p.x, y: p.y + (p.y == r.minY ? corner : -corner)))
            }
            NSColor.white.setStroke()
            brackets.stroke()
            let width = Int(ceil(r.maxX * pixelScale) - floor(r.minX * pixelScale))
            let height = Int(ceil(r.maxY * pixelScale) - floor(r.minY * pixelScale))
            let label = "\(width) × \(height) px"
            let labelHeight = badgeFrame(label, at: .zero).height
            var at = NSPoint(x: r.minX + 8, y: r.minY - labelHeight - 10 < 4 ? r.maxY + 10 : r.minY - labelHeight - 10)
            let hintFrame = badgeFrame(hint, at: hintAt)
            if !hintFrame.intersects(r), badgeFrame(label, at: at).intersects(hintFrame) {
                at.y = hintFrame.minY - labelHeight - 8
            }
            badge(label, at: at)
        } else {
            bounds.fill()
        }
        badge(hint, at: hintAt, avoiding: selection)
    }
}

func makeRegionPanel(frame: NSRect, screen: NSScreen? = nil, finish: @escaping (NSRect?) -> Void) -> RegionPanel {
    // contentRect 원점은 screen에 상대적이다. 전달받은 전역 좌표를 두 번 더하지 않는다.
    let panel = RegionPanel(
        contentRect: NSRect(origin: .zero, size: frame.size), styleMask: [.borderless, .nonactivatingPanel],
        backing: .buffered, defer: false, screen: screen)
    panel.setFrame(frame, display: false)
    panel.level = .statusBar
    panel.isOpaque = false
    panel.backgroundColor = .clear
    panel.hasShadow = false
    panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
    panel.becomesKeyOnlyIfNeeded = false
    panel.acceptsMouseMovedEvents = true
    let view = RegionView(frame: NSRect(origin: .zero, size: frame.size))
    view.pixelScale = screen?.backingScaleFactor ?? 1
    view.finish = finish
    panel.contentView = view
    return panel
}

func showRegionPanels(_ panels: [RegionPanel], prior: NSCursor?, startCursor: Bool = true) {
    regionCursorLease?.stop()
    let lease = RegionCursorLease(panels)
    regionCursorLease = lease
    panels.forEach { $0.priorCursor = prior }
    let target = panels.first(where: { NSMouseInRect(NSEvent.mouseLocation, $0.frame, false) })
    panels.filter { $0 !== target }.forEach { $0.orderFrontRegardless() }
    if let panel = target, let view = panel.contentView as? RegionView {
        panel.makeKeyAndOrderFront(nil)
        panel.makeFirstResponder(view)
    }
    if startCursor { lease.start() }
}

func dismissRegionPanels(_ panels: [RegionPanel]) {
    let lease = regionCursorLease
    let sameSession =
        lease?.panels.count == panels.count
        && panels.allSatisfy { panel in lease?.panels.contains(where: { $0 === panel }) == true }
    let ownsCursor =
        sameSession && lease?.foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier
        && panels.contains(where: { $0.isVisible && $0.isKeyWindow })
    if sameSession {
        regionCursorLease = nil
        lease?.stop()
    }
    panels.forEach {
        $0.discardCursorRects()
        $0.orderOut(nil)
    }
    let locked = (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool == true
    if ownsCursor && !locked { panels.first?.priorCursor?.set() }
}

final class RegionLauncher: NSObject, NSApplicationDelegate {
    let ready: () -> Void
    init(_ ready: @escaping () -> Void) { self.ready = ready }
    func applicationDidFinishLaunching(_ notification: Notification) {
        // 시작 중에 만든 창의 커서는 AppKit의 launch/key 전환에 덮일 수 있다.
        DispatchQueue.main.async { self.ready() }
    }
}

func runRegionUI(_ ready: @escaping () -> Void) -> Never {
    guard let session = CGSessionCopyCurrentDictionary() as? [String: Any],
        session[kCGSessionOnConsoleKey as String] as? Bool == true
    else { fail(13, "화면 세션을 확인하지 못해 영역 선택을 취소했습니다.") }
    if session["CGSSessionScreenIsLocked"] as? Bool == true { fail(13, "Mac 잠금으로 영역 선택을 취소했습니다.") }
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    let launcher = RegionLauncher(ready)
    app.delegate = launcher
    withExtendedLifetime(launcher) { app.run() }
    exit(12)
}

func selectRegion() -> Never {
    let prior = NSCursor.currentSystem
    runRegionUI {
        var panels: [RegionPanel] = []
        var settled = false
        func settle(_ rect: NSRect?) {
            if settled { return }
            settled = true
            escapeTimer?.invalidate()
            dismissRegionPanels(panels)
            guard let rect = rect else { exit(13) }
            let r = topLeftRect(rect)
            json(["x": r.minX, "y": r.minY, "w": r.width, "h": r.height])
            exit(0)
        }
        for screen in NSScreen.screens {
            panels.append(makeRegionPanel(frame: screen.frame, screen: screen, finish: settle))
        }
        if panels.isEmpty { fail(11, "영역을 선택할 화면이 없습니다.") }
        showRegionPanels(panels, prior: prior)
        watchEscape { settle(nil) }
    }
}

func frozenJSONLine(_ value: [String: Any]) throws {
    let data = try JSONSerialization.data(withJSONObject: value)
    guard data.count + 1 <= 64 * 1024 else { throw FrozenRegionError.invalid("캡처 응답의 크기가 제한을 초과했습니다.") }
    FileHandle.standardOutput.write(data)
    FileHandle.standardOutput.write(Data([10]))
}

func frozenInteger(_ object: Any?) -> Int64? {
    guard let number = object as? NSNumber, CFGetTypeID(number) != CFBooleanGetTypeID(), number.doubleValue.isFinite,
        number.doubleValue == Double(number.int64Value)
    else { return nil }
    return number.int64Value
}

func frozenAdmissionReply(_ line: Data, nonce: String, snapshotId: String, reservation: Int64) throws {
    guard line.count < 4096, let ack = try JSONSerialization.jsonObject(with: line) as? [String: Any],
        frozenInteger(ack["schema"]) == 1, ack["status"] as? String == "admitted",
        ack["nonce"] as? String == nonce, ack["snapshotId"] as? String == snapshotId,
        frozenInteger(ack["reservationBytes"]) == reservation, reservation > 0, reservation <= 512 * 1024 * 1024
    else {
        throw FrozenRegionError.invalid("캡처 메모리 입장 응답의 식별자 또는 예약량이 다릅니다.")
    }
}

// stdin 대기는 worker에서만 한다. 주 스레드의 Esc·잠금·취소 타이머는 계속 동작한다.
func frozenAdmission(nonce: String, snapshotId: String, reservation: Int64) async throws {
    try await Task.detached(priority: .userInitiated) {
        let started = mach_continuous_time()
        var line = Data()
        var byte: UInt8 = 0
        while line.count < 4096 {
            guard FrozenClock.milliseconds(started, mach_continuous_time()) < 15_000 else {
                throw FrozenRegionError.invalid("캡처 메모리 입장 응답이 시간 안에 도착하지 않았습니다.")
            }
            var descriptor = pollfd(fd: STDIN_FILENO, events: Int16(POLLIN), revents: 0)
            let polled = poll(&descriptor, 1, 50)
            if polled < 0 && errno == EINTR { continue }
            guard polled >= 0 else { throw FrozenRegionError.invalid("캡처 메모리 입장 응답을 읽지 못했습니다.") }
            if polled == 0 { continue }
            let count = Darwin.read(STDIN_FILENO, &byte, 1)
            if count < 0 && errno == EINTR { continue }
            guard count == 1 else { throw FrozenRegionError.invalid("캡처 메모리 입장이 거절됐거나 응답이 끝났습니다.") }
            if byte == 10 {
                try frozenAdmissionReply(line, nonce: nonce, snapshotId: snapshotId, reservation: reservation)
                return
            }
            line.append(byte)
        }
        throw FrozenRegionError.invalid("캡처 메모리 입장 응답이4KiB 제한을 초과했습니다.")
    }.value
}

struct FrozenDisplayState: Equatable {
    let id: UInt32
    let frame: CGRect, uiFrame: NSRect
    let backingScale: CGFloat
    let rotation: Double
    let modeWidth: Int, modeHeight: Int
    static func current() throws -> [FrozenDisplayState] {
        let states = try NSScreen.screens.map { screen -> FrozenDisplayState in
            guard
                let id = (screen.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value,
                id != 0, let mode = CGDisplayCopyDisplayMode(id)
            else {
                throw FrozenRegionError.invalid("현재 화면의 배율과 구성을 확인하지 못했습니다.")
            }
            return FrozenDisplayState(
                id: id, frame: CGDisplayBounds(id), uiFrame: screen.frame, backingScale: screen.backingScaleFactor,
                rotation: CGDisplayRotation(id), modeWidth: mode.pixelWidth, modeHeight: mode.pixelHeight)
        }
        guard !states.isEmpty, states.count <= 16 else { throw FrozenRegionError.invalid("캡처할 화면 구성이 올바르지 않습니다.") }
        return states.sorted { $0.id < $1.id }
    }
}

struct FrozenCaptureItem {
    let plan: FrozenScreenPlan
    let filter: SCContentFilter
    let configuration: SCStreamConfiguration
}

var activeFrozenRegion: FrozenRegionSession?
final class FrozenRegionSession {
    let nonce: String, snapshotId = UUID().uuidString
    private let output: FrozenRawOutput
    private let foreground: pid_t?
    private let priorCursor: NSCursor?
    private let fixtureWindow: UInt32?, fixtureOwner: pid_t?
    private let fixtureRect: CGRect?, fixtureProceed: String?
    private var topology: [FrozenDisplayState] = []
    private var snapshots: [FrozenSnapshot] = []
    private var panels: [RegionPanel] = []
    private var watchTimer: Timer?
    private var task: Task<Void, Never>?
    private var stopped = false, completing = false, fixtureSent = false
    private var uiShown = false
    private var ticks: [String: UInt64] = ["processStartTicks": frozenProcessStart]
    private var mouseEventUptime: Double?

    init(outputPath: String, nonce: String) throws {
        guard nonce.utf8.count == 36, UUID(uuidString: nonce) != nil, !outputPath.utf8.contains(0) else {
            throw FrozenRegionError.invalid("캡처 요청 식별자 또는 출력 경로가 올바르지 않습니다.")
        }
        self.nonce = nonce
        output = try FrozenRawOutput(outputPath)
        let options = [
            option("--fixture-window-id"), option("--fixture-owner-pid"), option("--fixture-auto-rect"),
            option("--fixture-proceed-file"),
        ]
        if options.contains(where: { $0 != nil }) {
            guard options.allSatisfy({ $0 != nil }), let window = UInt32(options[0]!), window > 0,
                let owner = Int32(options[1]!), owner > 0
            else { throw FrozenRegionError.invalid("자체 창 검사의 인자가 올바르지 않습니다.") }
            let components = options[2]!.split(separator: ",").compactMap { Double($0) }
            guard components.count == 4, components.allSatisfy({ $0.isFinite }), components[0] >= 0, components[1] >= 0,
                components[2] > 0, components[3] > 0
            else { throw FrozenRegionError.invalid("자체 창 검사 영역이 올바르지 않습니다.") }
            let proceed = options[3]!
            let signal = URL(fileURLWithPath: proceed)
            let parent = URL(fileURLWithPath: outputPath).deletingLastPathComponent()
            var status = stat()
            guard proceed.hasPrefix("/"), !proceed.utf8.contains(0), signal.standardizedFileURL.path == proceed,
                signal.deletingLastPathComponent() == parent, signal.path != outputPath, lstat(proceed, &status) == -1,
                errno == ENOENT
            else {
                throw FrozenRegionError.invalid("자체 창 진행 표식은 새 전용 출력 폴더 안에 있어야 합니다.")
            }
            fixtureWindow = window
            fixtureOwner = owner
            fixtureRect = CGRect(x: components[0], y: components[1], width: components[2], height: components[3])
            fixtureProceed = proceed
        } else {
            fixtureWindow = nil
            fixtureOwner = nil
            fixtureRect = nil
            fixtureProceed = nil
        }
        foreground = NSWorkspace.shared.frontmostApplication?.processIdentifier
        priorCursor = NSCursor.currentSystem
    }
    private func contextValid(keyRequired: Bool = false) -> Bool {
        guard !stopped, activeFrozenRegion === self, foreground != nil,
            foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier,
            let session = CGSessionCopyCurrentDictionary() as? [String: Any],
            session[kCGSessionOnConsoleKey as String] as? Bool == true,
            session["CGSSessionScreenIsLocked"] as? Bool != true,
            !CGEventSource.keyState(.combinedSessionState, key: 53)
        else { return false }
        if !topology.isEmpty, (try? FrozenDisplayState.current()) != topology { return false }
        if keyRequired {
            guard let lease = regionCursorLease, lease.panels.count == panels.count,
                lease.panels.allSatisfy({ candidate in panels.contains(where: { $0 === candidate }) }),
                let key = panels.first(where: { $0.isVisible && $0.isKeyWindow }),
                lease.dragOwner == nil || lease.dragOwner?.window === key
            else { return false }
        }
        return !stopped && activeFrozenRegion === self
            && foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier
    }
    private var timings: [String: Any] {
        var result: [String: Any] = ticks.mapValues { $0 as Any }
        result["timebaseNumer"] = FrozenClock.timebase.numer
        result["timebaseDenom"] = FrozenClock.timebase.denom
        let phases = [
            ("metadataMs", "metadataStartTicks", "metadataReadyTicks"), ("admissionMs", "planTicks", "admittedTicks"),
            ("snapshotMs", "snapshotStartTicks", "snapshotReadyTicks"), ("uiDrawMs", "uiShowTicks", "firstDrawTicks"),
            ("mouseUpToRawMs", "mouseUpHandledTicks", "rawReadyTicks"),
            ("processToRawMs", "processStartTicks", "rawReadyTicks"),
        ]
        for (name, start, end) in phases {
            if let a = ticks[start], let b = ticks[end] { result[name] = FrozenClock.milliseconds(a, b) }
        }
        if let uptime = mouseEventUptime { result["mouseEventTimestampUptimeSeconds"] = uptime }
        result["drawScope"] = "AppKit draw 완료; GPU firstPresent 측정 아님"
        return result
    }
    private func message(_ status: String) -> [String: Any] {
        [
            "schema": 1, "status": status, "nonce": nonce, "snapshotId": snapshotId,
            "clockDomain": "mach_continuous_time", "timings": timings,
        ]
    }
    func start() {
        let timer = Timer(timeInterval: 0.03, repeats: true) { [weak self] timer in
            guard let self = self, !self.stopped else {
                timer.invalidate()
                return
            }
            guard self.contextValid(keyRequired: self.uiShown) else { self.end(FrozenRegionError.cancelled) }
            if FrozenClock.milliseconds(frozenProcessStart, mach_continuous_time()) > 180_000 {
                self.end(FrozenRegionError.invalid("영역 캡처 시간이 초과되었습니다. 다시 시도하십시오."))
            }
            self.advanceFixture()
        }
        watchTimer = timer
        RunLoop.main.add(timer, forMode: .common)
        task = Task { @MainActor [weak self] in
            guard let self = self else { return }
            do { try await self.prepare() } catch { if !self.stopped { self.end(error) } }
        }
    }
    @MainActor private func prepare() async throws {
        guard contextValid() else { throw FrozenRegionError.cancelled }
        topology = try FrozenDisplayState.current()
        ticks["metadataStartTicks"] = mach_continuous_time()
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        guard contextValid() else { throw FrozenRegionError.cancelled }
        var items: [FrozenCaptureItem] = []
        if let windowId = fixtureWindow, let owner = fixtureOwner {
            guard let window = content.windows.first(where: { $0.windowID == windowId }),
                window.owningApplication?.processID == owner,
                window.isOnScreen, window.frame.width > 0, window.frame.height > 0,
                let display = topology.first(where: {
                    $0.frame.contains(CGPoint(x: window.frame.midX, y: window.frame.midY))
                })
            else {
                throw FrozenRegionError.invalid("검사 창의 소유자 또는 화면 위치를 확인하지 못했습니다.")
            }
            let filter = SCContentFilter(desktopIndependentWindow: window)
            items.append(
                try item(
                    filter: filter, displayId: display.id, frame: window.frame,
                    uiFrame: CGRect(
                        x: window.frame.minX, y: (NSScreen.screens.first?.frame.height ?? 0) - window.frame.maxY,
                        width: window.frame.width, height: window.frame.height), rotation: display.rotation,
                    window: true))
        } else {
            for state in topology {
                guard let display = content.displays.first(where: { $0.displayID == state.id }) else {
                    throw FrozenRegionError.invalid("계획한 화면을 캡처 목록에서 찾지 못했습니다.")
                }
                items.append(
                    try item(
                        filter: SCContentFilter(display: display, excludingWindows: []), displayId: state.id,
                        frame: state.frame, uiFrame: state.uiFrame, rotation: state.rotation, window: false))
            }
        }
        let reservation = try frozenReservation(items.map { $0.plan })
        if let rect = fixtureRect, let plan = items.first?.plan {
            _ = try frozenPixelBox(
                rect.offsetBy(dx: plan.frame.minX, dy: plan.frame.minY), plan: plan, snapshotId: snapshotId,
                expectedId: snapshotId, drawnId: snapshotId)
        }
        ticks["metadataReadyTicks"] = mach_continuous_time()
        ticks["planTicks"] = mach_continuous_time()
        var planMessage = message("plan")
        planMessage["snapshotBytes"] = reservation.snapshot
        planMessage["reservationBytes"] = reservation.reservation
        planMessage["screens"] = items.map { $0.plan.metadata }
        try frozenJSONLine(planMessage)
        try await frozenAdmission(nonce: nonce, snapshotId: snapshotId, reservation: reservation.reservation)
        guard contextValid() else { throw FrozenRegionError.cancelled }
        ticks["admittedTicks"] = mach_continuous_time()
        ticks["snapshotStartTicks"] = mach_continuous_time()
        for item in items {
            guard contextValid() else { throw FrozenRegionError.cancelled }
            let began = mach_continuous_time()
            let image = try await SCScreenshotManager.captureImage(
                contentFilter: item.filter, configuration: item.configuration)
            guard contextValid() else { throw FrozenRegionError.cancelled }
            let pixels = try autoreleasepool {
                try FrozenPixels(copying: image, width: item.plan.width, height: item.plan.height)
            }
            guard contextValid() else { throw FrozenRegionError.cancelled }
            snapshots.append(
                FrozenSnapshot(
                    id: snapshotId, plan: item.plan, pixels: pixels, started: began, ready: mach_continuous_time()))
        }
        ticks["snapshotReadyTicks"] = mach_continuous_time()
        var frozen = message("frozen")
        frozen["screens"] = snapshots.map {
            [
                "displayId": $0.plan.displayId, "snapshotId": $0.id, "acquiredStartTicks": $0.acquiredStart,
                "acquiredReadyTicks": $0.acquiredReady,
            ] as [String: Any]
        }
        try frozenJSONLine(frozen)
        guard contextValid() else { throw FrozenRegionError.cancelled }
        showFrozenPanels()
    }
    private func item(
        filter: SCContentFilter, displayId: UInt32, frame: CGRect, uiFrame: NSRect, rotation: Double, window: Bool
    ) throws -> FrozenCaptureItem {
        guard filter.contentRect.size == frame.size else { throw FrozenRegionError.invalid("화면의 논리 크기와 캡처 크기가 다릅니다.") }
        let capture = try capturePlan(size: filter.contentRect.size, scale: CGFloat(filter.pointPixelScale))
        let plan = FrozenScreenPlan(
            displayId: displayId, frame: frame, uiFrame: uiFrame, width: capture.width, height: capture.height,
            scale: CGFloat(filter.pointPixelScale), rotation: rotation)
        try plan.validate()
        let configuration = SCStreamConfiguration()
        configuration.showsCursor = false
        configuration.capturesAudio = false
        configuration.captureResolution = .best
        configuration.width = plan.width
        configuration.height = plan.height
        if window { configuration.ignoreShadowsSingleWindow = true }
        return FrozenCaptureItem(plan: plan, filter: filter, configuration: configuration)
    }
    private func showFrozenPanels() {
        for snapshot in snapshots {
            let screen = NSScreen.screens.first {
                ($0.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value
                    == snapshot.plan.displayId
            }
            let panel = makeRegionPanel(frame: snapshot.plan.uiFrame, screen: screen) { [weak self] rect in
                self?.complete(rect)
            }
            let view = panel.contentView as! RegionView
            view.pixelScale = snapshot.plan.output.scale
            view.frozenSnapshot = snapshot
            view.didDrawSnapshot = { [weak self] id in
                guard let self = self, !self.stopped, id == self.snapshotId else { return }
                if self.ticks["firstDrawTicks"] == nil { self.ticks["firstDrawTicks"] = mach_continuous_time() }
            }
            view.didHandleMouseUp = { [weak self] event in
                guard let self = self, !self.stopped else { return }
                self.ticks["mouseUpHandledTicks"] = mach_continuous_time()
                self.mouseEventUptime = event.timestamp
            }
            panels.append(panel)
        }
        ticks["uiShowTicks"] = mach_continuous_time()
        showRegionPanels(panels, prior: priorCursor)
        uiShown = true
        regionCursorLease?.extraValidation = { [weak self] in self?.contextValid() == true }
        regionCursorLease?.didPublish = { [weak self] in
            guard let self = self, self.ticks["selectableTicks"] == nil else { return }
            self.ticks["selectableTicks"] = mach_continuous_time()
        }
    }
    private func advanceFixture() {
        guard !fixtureSent, uiShown, let signal = fixtureProceed, let rect = fixtureRect,
            let panel = panels.first, let view = panel.contentView as? RegionView,
            view.cursorFrameReady, view.renderedSnapshotId == snapshotId, regionCursorLease?.published == true
        else { return }
        var status = stat()
        if lstat(signal, &status) != 0 {
            if errno == ENOENT { return }
            end(FrozenRegionError.invalid("자체 창 진행 표식을 읽지 못했습니다."))
        }
        guard status.st_uid == getuid(), status.st_mode & S_IFMT == S_IFREG, status.st_nlink == 1,
            status.st_size <= 4096
        else {
            end(FrozenRegionError.invalid("자체 창 진행 표식의 소유권 또는 형식이 다릅니다."))
        }
        guard NSMouseInRect(NSEvent.mouseLocation, panel.frame, false) else { return }
        fixtureSent = true
        func event(_ type: NSEvent.EventType, _ point: NSPoint) -> NSEvent {
            NSEvent.mouseEvent(
                with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                windowNumber: panel.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 0)!
        }
        view.mouseDown(with: event(.leftMouseDown, NSPoint(x: rect.minX, y: view.bounds.height - rect.minY)))
        view.mouseUp(with: event(.leftMouseUp, NSPoint(x: rect.maxX, y: view.bounds.height - rect.maxY)))
    }
    private func complete(_ rect: NSRect?) {
        guard !stopped, !completing else { return }
        guard let rect = rect else { end(FrozenRegionError.cancelled) }
        guard contextValid(keyRequired: true), let owner = regionCursorLease?.dragOwner,
            let snapshot = owner.frozenSnapshot, snapshots.contains(where: { $0 === snapshot }),
            owner.renderedSnapshotId == snapshotId, snapshot.id == snapshotId,
            panels.allSatisfy({ ($0.contentView as? RegionView)?.cursorFrameReady == true })
        else {
            end(FrozenRegionError.cancelled)
        }
        completing = true
        do {
            let box = try frozenPixelBox(
                topLeftRect(rect), plan: snapshot.plan.output, snapshotId: snapshot.id, expectedId: snapshotId,
                drawnId: owner.renderedSnapshotId)
            ticks["cropReadyTicks"] = mach_continuous_time()
            guard contextValid(keyRequired: true) else { throw FrozenRegionError.cancelled }
            detachPanels()
            let ratio = snapshot.plan.scale / snapshot.plan.output.scale
            if ratio > 1 {
                try output.write(
                    snapshot.pixels.reduced(box, by: ratio),
                    box: FrozenPixelBox(x: 0, y: 0, width: box.width, height: box.height))
            } else {
                try output.write(snapshot.pixels, box: box)
            }
            guard contextValid() else { throw FrozenRegionError.cancelled }
            ticks["rawReadyTicks"] = mach_continuous_time()
            var pass = message("pass")
            pass["drawnSnapshotId"] = snapshotId
            pass["selectedDisplayId"] = snapshot.plan.displayId
            pass["width"] = box.width
            pass["height"] = box.height
            pass["rawBytes"] = box.rawBytes
            pass["sourceRectPixels"] = box.metadata
            try frozenJSONLine(pass)
            cleanup()
            exit(0)
        } catch { end(error) }
    }
    private func detachPanels() {
        uiShown = false
        dismissRegionPanels(panels)
        for panel in panels {
            if let view = panel.contentView as? RegionView {
                view.finish = nil
                view.didDrawSnapshot = nil
                view.didHandleMouseUp = nil
                view.frozenSnapshot = nil
            }
            panel.contentView = nil
            panel.close()
        }
        panels.removeAll()
    }
    private func cleanup() {
        guard !stopped else { return }
        stopped = true
        watchTimer?.invalidate()
        watchTimer = nil
        task?.cancel()
        task = nil
        detachPanels()
        snapshots.removeAll()
        if activeFrozenRegion === self { activeFrozenRegion = nil }
    }
    private func end(_ error: Error) -> Never {
        cleanup()
        output.discard()
        if case FrozenRegionError.cancelled = error { fail(13, "영역 캡처가 취소되었습니다.") }
        if case FrozenRegionError.invalid(let message) = error { fail(12, message) }
        let native = error as NSError
        if native.domain == SCStreamErrorDomain && native.code == SCStreamError.Code.userDeclined.rawValue {
            fail(10, "화면 기록 권한이 없습니다.")
        }
        fail(12, "고정 화면 캡처를 완료하지 못했습니다: \(native.localizedDescription)")
    }
}

func frozenRegionCapture() -> Never {
    do {
        guard let path = option("--out"), let nonce = option("--nonce") else {
            throw FrozenRegionError.invalid("--out과 --nonce가 필요합니다.")
        }
        let session = try FrozenRegionSession(outputPath: path, nonce: nonce)
        requirePermission()
        activeFrozenRegion = session
        runRegionUI { session.start() }
    } catch FrozenRegionError.invalid(let message) { fail(12, message) } catch { fail(12, "고정 화면 캡처 요청을 준비하지 못했습니다.") }
}

// OS의 그림자·래스터 표현은 원본 TIFF와 다를 수 있어 실제 표시의 크기·핫스팟·색 특징을 확인한다.
func captureCursorAppearance(_ cursor: NSCursor?) -> (custom: Bool, mintPixels: Int, whitePixels: Int) {
    guard let cursor = cursor, cursor.image.size == NSSize(width: 36, height: 36),
        cursor.hotSpot == NSPoint(x: 18, y: 18)
    else { return (false, 0, 0) }
    var mintPixels = 0
    var whitePixels = 0
    if let data = cursor.image.tiffRepresentation, let bitmap = NSBitmapImageRep(data: data) {
        for y in 0..<bitmap.pixelsHigh {
            for x in 0..<bitmap.pixelsWide {
                if let c = bitmap.colorAt(x: x, y: y)?.usingColorSpace(.sRGB), c.alphaComponent > 0.8 {
                    if c.greenComponent > 0.7 && c.blueComponent > 0.55 && c.redComponent > 0.35 && c.redComponent < 0.7
                        && c.greenComponent - c.redComponent > 0.15
                    {
                        mintPixels += 1
                    }
                    if min(c.redComponent, c.greenComponent, c.blueComponent) > 0.9 { whitePixels += 1 }
                }
            }
        }
    }
    return (mintPixels >= 20 && whitePixels >= 3, mintPixels, whitePixels)
}

// 커서의 크기·핫스팟과 해상도별 원본 픽셀이다. OS는 같은 커서도 호출마다 다른 개수의 해상도로 돌려준다.
struct CursorImage {
    let size: NSSize, hotSpot: NSPoint
    let pixels: [String: [UInt8]]
}
func cursorPixels(_ cursor: NSCursor?) -> CursorImage? {
    guard let cursor = cursor, let data = cursor.image.tiffRepresentation else { return nil }
    var pixels: [String: [UInt8]] = [:]
    for rep in NSBitmapImageRep.imageReps(with: data) {
        guard let image = (rep as? NSBitmapImageRep)?.cgImage, image.width > 0, image.height > 0, image.width <= 1024,
            image.height <= 1024
        else { return nil }
        var bytes = [UInt8](repeating: 0, count: image.width * image.height * 4)
        let drawn = bytes.withUnsafeMutableBytes { buffer -> Bool in
            guard
                let context = CGContext(
                    data: buffer.baseAddress, width: image.width, height: image.height, bitsPerComponent: 8,
                    bytesPerRow: image.width * 4,
                    space: CGColorSpace(name: CGColorSpace.sRGB)!,
                    bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
            else { return false }
            context.setBlendMode(.copy)
            context.interpolationQuality = .none
            context.draw(image, in: CGRect(x: 0, y: 0, width: image.width, height: image.height))
            return true
        }
        guard drawn else { return nil }
        pixels["\(image.width)x\(image.height)"] = bytes
    }
    return pixels.isEmpty ? nil : CursorImage(size: cursor.image.size, hotSpot: cursor.hotSpot, pixels: pixels)
}
// 서로 다른 해상도를 표본으로 섞으면 같은 커서도 가장자리가 달라진다. 양쪽에 있는 같은 해상도를 모두 비교하고, 없으면 실패다.
func sameCursor(_ a: CursorImage?, _ b: CursorImage?) -> Bool {
    guard let a = a, let b = b, a.size == b.size, a.hotSpot == b.hotSpot else { return false }
    let common = Set(a.pixels.keys).intersection(b.pixels.keys)
    return !common.isEmpty
        && common.allSatisfy { key in
            let x = a.pixels[key]!
            let y = b.pixels[key]!
            return x.count == y.count && zip(x, y).allSatisfy { abs(Int($0) - Int($1)) <= 1 }
        }
}

// 실제 비활성 패널과 OS 커서를 검사한다. 화면 픽셀·일반 클립보드·전역 키는 읽지 않는다.
func captureCursorGate() -> Never {
    let completion = option("--finish") ?? "confirm"
    let nonce: String = option("--nonce") ?? ""
    guard ["confirm", "cancel", "fast-confirm", "fast-cancel", "queued-cancel"].contains(completion) else {
        fail(12, "커서 게이트 종료 방식이 올바르지 않습니다.")
    }
    guard let session = CGSessionCopyCurrentDictionary() as? [String: Any],
        session[kCGSessionOnConsoleKey as String] as? Bool == true
    else { fail(12, "실제 콘솔 세션이 없어 커서 검사를 차단했습니다.") }
    guard session["CGSSessionScreenIsLocked"] as? Bool != true else { fail(12, "커서 게이트는 잠금 해제된 Mac에서 실행하십시오.") }
    guard let foreground = NSWorkspace.shared.frontmostApplication?.processIdentifier, !NSScreen.screens.isEmpty else {
        fail(12, "실제 GUI 세션을 확인하지 못했습니다.")
    }
    let initialMouse = NSEvent.mouseLocation
    let prior = NSCursor.currentSystem
    guard let baseline = cursorPixels(prior) else { fail(12, "원래 시스템 커서를 확인하지 못해 검사를 차단했습니다.") }
    runRegionUI {
        let mouse = NSEvent.mouseLocation
        guard mouse == initialMouse else {
            json([
                "schema": 1, "contract": "mac-region-cursor-v2", "nonce": nonce, "completion": completion,
                "status": "blocked", "reason": "검사 준비 중 포인터가 이동했습니다.",
                "initialPointer": NSStringFromPoint(initialMouse), "pointer": NSStringFromPoint(mouse), "checks": [],
            ])
            exit(12)
        }
        var shown: [RegionPanel] = []
        var outcomes: [String] = []
        var selections: [String] = []
        let screens = NSScreen.screens
        for screen in screens {
            let panel = makeRegionPanel(frame: screen.frame, screen: screen) { rect in
                outcomes.append(rect == nil ? "cancel" : "confirm")
                selections.append(rect.map { NSStringFromRect($0) } ?? "cancel")
                dismissRegionPanels(shown)
            }
            shown.append(panel)
        }
        let geometry: [[String: Any]] = zip(screens, shown).map { screen, panel in
            [
                "screenFrame": NSStringFromRect(screen.frame), "panelFrame": NSStringFromRect(panel.frame),
                "pass": panel.frame == screen.frame && panel.contentView?.bounds.size == screen.frame.size
                    && (panel.contentView as? RegionView)?.pixelScale == screen.backingScaleFactor && !panel.isOpaque,
            ]
        }
        guard !geometry.isEmpty, geometry.allSatisfy({ $0["pass"] as? Bool == true }),
            let panel = shown.first(where: { NSMouseInRect(mouse, $0.frame, false) })
        else {
            json([
                "schema": 1, "contract": "mac-region-cursor-v2", "nonce": nonce, "completion": completion,
                "status": "fail", "reason": "실제 화면과 영역 선택창의 좌표가 다릅니다.", "panelGeometry": geometry, "checks": [],
            ])
            exit(12)
        }
        let view = panel.contentView as! RegionView
        showRegionPanels(shown, prior: prior, startCursor: completion != "queued-cancel")
        guard let lease = regionCursorLease else { fail(12, "선택창의 준비 상태를 확인하지 못했습니다.") }
        if completion.hasPrefix("fast-") || completion == "queued-cancel" {
            func event(_ type: NSEvent.EventType, _ point: NSPoint) -> NSEvent {
                NSEvent.mouseEvent(
                    with: type, location: point, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                    windowNumber: panel.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 0)!
            }
            view.mouseDown(with: event(.leftMouseDown, NSPoint(x: 120, y: 80)))
            view.mouseUp(with: event(.leftMouseUp, NSPoint(x: 180, y: 120)))
            let queued = lease.completionPending && outcomes.isEmpty && !lease.published
            let expected = completion == "fast-confirm" ? "confirm" : "cancel"
            let expectedRect = NSStringFromRect(panel.convertToScreen(NSRect(x: 120, y: 80, width: 60, height: 40)))
            if completion == "fast-cancel" {
                let escape = NSEvent.keyEvent(
                    with: .keyDown, location: .zero, modifierFlags: [], timestamp: ProcessInfo.processInfo.systemUptime,
                    windowNumber: panel.windowNumber, context: nil, characters: "", charactersIgnoringModifiers: "",
                    isARepeat: false, keyCode: 53)!
                view.keyDown(with: escape)
            } else if completion == "queued-cancel" {
                let prepare = Timer(timeInterval: 0.01, repeats: true) { timer in
                    guard shown.allSatisfy({ ($0.contentView as? RegionView)?.hasRendered == true }) else { return }
                    timer.invalidate()
                    guard lease.requestCursor(),
                        lease.observationStatus(custom: true, checkedAt: ProcessInfo.processInfo.systemUptime) == .ready
                    else { fail(12, "완료 순서 검사의 준비 상태가 올바르지 않습니다.") }
                    let escape = NSEvent.keyEvent(
                        with: .keyDown, location: .zero, modifierFlags: [],
                        timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: panel.windowNumber, context: nil,
                        characters: "\u{1b}", charactersIgnoringModifiers: "\u{1b}", isARepeat: false, keyCode: 53)!
                    NSApplication.shared.postEvent(escape, atStart: false)
                    lease.scheduleCompletion()
                }
                RunLoop.main.add(prepare, forMode: .common)
            }
            var finishedAt: Double?
            let timer = Timer(timeInterval: 0.03, repeats: true) { timer in
                let now = ProcessInfo.processInfo.systemUptime
                if outcomes.isEmpty {
                    if let first = lease.firstAttemptAt, now - first > RegionCursorLease.preparationLimit + 0.5 {
                        fail(12, "빠른 영역 선택 완료가 시간 안에 도착하지 않았습니다.")
                    }
                    return
                }
                if finishedAt == nil { finishedAt = now }
                if now - finishedAt! < 0.1 { return }
                timer.invalidate()
                let before = outcomes
                let updateCount = lease.updates
                lease.update()
                let restored = sameCursor(cursorPixels(NSCursor.currentSystem), baseline)
                let stable =
                    NSEvent.mouseLocation == initialMouse
                    && foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier
                let checks: [[String: Any]] = [
                    ["name": "queued-before-ready", "pass": queued],
                    ["name": "outcome-once", "pass": outcomes == [expected]],
                    [
                        "name": "selection-preserved",
                        "pass": selections == [expected == "confirm" ? expectedRect : "cancel"],
                    ],
                    [
                        "name": "session-released",
                        "pass": regionCursorLease == nil && !lease.completionPending
                            && shown.allSatisfy { !$0.isVisible },
                    ],
                    ["name": "cursor-restored", "pass": restored],
                    ["name": "stale-update-ignored", "pass": outcomes == before && lease.updates == updateCount],
                    [
                        "name": "ready-before-confirm",
                        "pass": expected == "cancel"
                            || (lease.published && lease.readyAt != nil && lease.firstAttemptAt != nil
                                && lease.readyAt! - lease.firstAttemptAt! <= RegionCursorLease.preparationLimit)
                            ,
                    ],
                ]
                let ok = stable && checks.allSatisfy { $0["pass"] as? Bool == true }
                let fastScope =
                    completion == "queued-cancel"
                    ? "Own AppKit key queue; simulated successful observation after a real cursor request; Esc enqueued before completion marker; not physical input"
                    : "Own full-screen panels; immediate local down/up before first publication; no external pointer or screen pixels"
                json([
                    "schema": 1, "contract": "mac-region-cursor-v2", "nonce": nonce, "completion": completion,
                    "status": stable ? (ok ? "pass" : "fail") : "blocked",
                    "reason": stable ? "" : "포인터 또는 전경 앱이 변경됐습니다.", "helperPID": Int(getpid()),
                    "environmentStable": stable, "productionPanels": true, "panelGeometry": geometry,
                    "fastChecks": checks, "outcomes": outcomes, "observationInjected": completion == "queued-cancel",
                    "scope": fastScope,
                ])
                exit(ok ? 0 : 12)
            }
            RunLoop.main.add(timer, forMode: .common)
            return
        }
        func safetyChecks() -> [[String: Any]] {
            var checks: [[String: Any]] = []
            func record(_ name: String, _ pass: Bool, _ details: [String: Any] = [:]) {
                checks.append(["name": name, "pass": pass, "details": details])
            }
            func lateEvents(_ target: RegionPanel) {
                let targetView = target.contentView as! RegionView
                targetView.resetCursorRects()
                let event = NSEvent.mouseEvent(
                    with: .mouseMoved, location: NSPoint(x: 40, y: 40), modifierFlags: [],
                    timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: target.windowNumber, context: nil,
                    eventNumber: 0, clickCount: 1, pressure: 0)!
                targetView.cursorUpdate(with: event)
                targetView.mouseMoved(with: event)
                targetView.mouseDown(with: event)
                targetView.mouseDragged(with: event)
                targetView.mouseUp(with: event)
            }
            func ownPanels(_ frames: [NSRect]) -> ([RegionPanel], () -> Int) {
                var owned: [RegionPanel] = []
                var finishes = 0
                for frame in frames {
                    let next = makeRegionPanel(frame: frame) { _ in
                        finishes += 1
                        dismissRegionPanels(owned)
                    }
                    next.isOpaque = true
                    next.backgroundColor = .darkGray
                    owned.append(next)
                }
                return (owned, { finishes })
            }
            lateEvents(panel)
            record("closed-events-ignored", !panel.isVisible && regionCursorLease == nil && outcomes == [completion])
            let (lost, cancelled) = ownPanels([panel.frame])
            showRegionPanels(lost, prior: prior)
            let lostLease = regionCursorLease
            lost[0].resignKey()
            lateEvents(lost[0])
            let didNotReacquire = !lost[0].isKeyWindow && cancelled() == 0 && lostLease?.handoff(to: lost[0]) == false
            regionCursorLease?.update()
            record(
                "key-loss-no-reacquire",
                didNotReacquire && cancelled() == 1 && regionCursorLease == nil && !lost[0].isVisible)
            let (next, nextFinishes) = ownPanels([panel.frame])
            showRegionPanels(next, prior: prior)
            let nextLease = regionCursorLease
            dismissRegionPanels(lost)
            lateEvents(lost[0])
            record(
                "stale-session-isolated",
                regionCursorLease === nextLease && next[0].isKeyWindow && nextFinishes() == 0
                    && nextLease?.dragOwner == nil)
            dismissRegionPanels(next)
            let screen = NSScreen.screens.first!.frame
            var away = NSRect(x: screen.minX + 8, y: screen.minY + 8, width: 80, height: 80)
            if NSMouseInRect(mouse, away, false) { away.origin = NSPoint(x: screen.maxX - 88, y: screen.maxY - 88) }
            let (pair, pairFinishes) = ownPanels([away, panel.frame])
            showRegionPanels(pair, prior: prior)
            pair[0].makeKeyAndOrderFront(nil)
            pair[1].makeKeyAndOrderFront(nil)
            lateEvents(pair[0])
            record(
                "panel-handoff-ignores-old-events",
                pair[1].isKeyWindow && pairFinishes() == 0 && regionCursorLease?.dragOwner == nil)
            let target = pair[1].contentView as! RegionView
            let down = NSEvent.mouseEvent(
                with: .leftMouseDown, location: NSPoint(x: 40, y: 40), modifierFlags: [],
                timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: pair[1].windowNumber, context: nil,
                eventNumber: 0, clickCount: 1, pressure: 0)!
            target.mouseDown(with: down)
            lateEvents(pair[0])
            record(
                "drag-owner-stays-on-start-panel",
                regionCursorLease?.handoff(to: pair[0]) == false && regionCursorLease?.dragOwner === target
                    && pair[1].isKeyWindow && pairFinishes() == 0)
            dismissRegionPanels(pair)
            let (moving, movedFinishes) = ownPanels([away, panel.frame])
            showRegionPanels(moving, prior: prior)
            let movingLease = regionCursorLease
            let moved =
                movingLease?.handoff(to: moving[0]) == true && moving[0].isKeyWindow
                && moving.allSatisfy { $0.isVisible } && movingLease?.published == false
            let foreign = makeRegionPanel(frame: away) { _ in }
            foreign.orderFrontRegardless()
            let rejectsForeign = movingLease?.handoff(to: foreign) == false
            foreign.orderOut(nil)
            let clicked = moving[1].contentView as! RegionView
            let directDown = NSEvent.mouseEvent(
                with: .leftMouseDown, location: NSPoint(x: 40, y: 40), modifierFlags: [],
                timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: moving[1].windowNumber, context: nil,
                eventNumber: 0, clickCount: 1, pressure: 0)!
            clicked.mouseDown(with: directDown)
            record(
                "owned-monitor-handoff",
                moved && rejectsForeign && movingLease?.dragOwner === clicked && moving[1].isKeyWindow
                    && moving.allSatisfy { $0.isVisible } && movedFinishes() == 0)
            dismissRegionPanels(moving)
            // 이 두 상태 경계는 최초 렌더가 끝난 실제 패널을 재사용한다.
            let savedFinish = view.finish
            let clockPanels = [panel]
            view.finish = { _ in dismissRegionPanels(clockPanels) }
            showRegionPanels(clockPanels, prior: prior)
            let clockLease = regionCursorLease!
            let beforeRequest = ProcessInfo.processInfo.systemUptime
            let requested = clockLease.requestCursor()
            let afterRequest = ProcessInfo.processInfo.systemUptime
            let first = clockLease.firstAttemptAt ?? -1
            clockLease.start()
            let late = clockLease.observationStatus(
                custom: true, checkedAt: first + RegionCursorLease.preparationLimit + 0.001)
            record(
                "publication-clock",
                requested && beforeRequest <= first && first <= afterRequest && clockLease.firstAttemptAt == first
                    && late == .expired && !clockLease.published && clockLease.readyAt == nil,
                [
                    "requested": requested,
                    "rendered": clockPanels.map { ($0.contentView as? RegionView)?.hasRendered ?? false },
                    "first": first, "key": clockPanels[0].isKeyWindow, "expired": late == .expired,
                ])
            dismissRegionPanels(clockPanels)
            let cancelPanels = [panel]
            var cancelFinishes = 0
            view.finish = { _ in
                cancelFinishes += 1
                dismissRegionPanels(cancelPanels)
            }
            showRegionPanels(cancelPanels, prior: prior)
            let cancelLease = regionCursorLease!
            let beganRequest = cancelLease.requestCursor()
            var completions = 0
            cancelLease.completeWhenReady { completions += 1 }
            let wasPending = cancelLease.completionPending
            cancelPanels[0].resignKey()
            let rejected =
                cancelLease.observationStatus(custom: true, checkedAt: ProcessInfo.processInfo.systemUptime)
                == .cancelled
            cancelLease.completeWhenReady { completions += 1 }
            cancelLease.completeWhenReady { completions += 1 }
            record(
                "completion-recheck",
                beganRequest && wasPending && rejected && completions == 0 && cancelFinishes == 1
                    && !cancelLease.completionPending && regionCursorLease == nil,
                [
                    "requested": beganRequest, "wasPending": wasPending, "rejected": rejected,
                    "finishes": cancelFinishes, "completions": completions,
                ])
            dismissRegionPanels(cancelPanels)
            view.finish = savedFinish
            let otherImage = NSImage(size: NSSize(width: 36, height: 36), flipped: false) { _ in
                NSColor.red.setFill()
                NSRect(x: 0, y: 0, width: 36, height: 36).fill()
                return true
            }
            let otherBaseline = NSImage(size: baseline.size, flipped: false) { rect in
                NSColor.black.setFill()
                rect.fill()
                return true
            }
            record(
                "same-size-other-color-rejected",
                !captureCursorAppearance(NSCursor(image: otherImage, hotSpot: NSPoint(x: 18, y: 18))).custom
                    && sameCursor(baseline, baseline)
                    && !sameCursor(cursorPixels(NSCursor(image: otherBaseline, hotSpot: baseline.hotSpot)), baseline))
            return checks
        }
        var rows: [[String: Any]] = []
        var environmentStable = true
        let stages = [
            "initial-stationary", "idle", "move-after-reset", "cursor-update-after-reset", "down-after-reset",
            "drag-after-reset", "drag-idle", "finish", "restored",
        ]
        var step = 0
        var bootstrapProbe: [String: Any]?
        var readyMs: Double?
        var phaseStarted = ProcessInfo.processInfo.systemUptime
        let timer = Timer(timeInterval: 0.1, repeats: true) { timer in
            if (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool == true {
                fail(12, "Mac 잠금으로 실제 커서 검사를 중단했습니다.")
            }
            if (step == 1 || step == 6) && ProcessInfo.processInfo.systemUptime - phaseStarted < 0.5 { return }
            if step == 0 && readyMs == nil {
                let observed = NSCursor.currentSystem
                let custom = captureCursorAppearance(observed).custom
                if bootstrapProbe == nil {
                    bootstrapProbe = [
                        "requestedMs": 100,
                        "observedMs": (ProcessInfo.processInfo.systemUptime - lease.startedAt) * 1000,
                        "customSystemCursor": custom, "systemSize": NSStringFromSize(observed?.image.size ?? .zero),
                        "state": lease.published ? "ready" : "preparing",
                    ]
                }
                guard lease.published, custom, let readyAt = lease.readyAt else { return }
                readyMs = (readyAt - lease.startedAt) * 1000
            }
            let event = NSEvent.mouseEvent(
                with: step == 5 ? .leftMouseDragged : step == 7 ? .leftMouseUp : .mouseMoved,
                location: step == 4 ? NSPoint(x: 120, y: 80) : NSPoint(x: 180, y: 120), modifierFlags: [],
                timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: panel.windowNumber, context: nil,
                eventNumber: 0, clickCount: 1, pressure: 0)!
            if (2...5).contains(step) { NSCursor.arrow.set() }
            if step == 2 { view.mouseMoved(with: event) }
            if step == 3 { view.cursorUpdate(with: event) }
            if step == 4 { view.mouseDown(with: event) }
            if step == 5 { view.mouseDragged(with: event) }
            if step == 7 {
                if completion == "confirm" {
                    view.mouseUp(with: event)
                } else {
                    let escape = NSEvent.keyEvent(
                        with: .keyDown, location: .zero, modifierFlags: [],
                        timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: panel.windowNumber, context: nil,
                        characters: "", charactersIgnoringModifiers: "", isARepeat: false, keyCode: 53)!
                    view.keyDown(with: escape)
                }
                step += 1
                return
            }
            let system = NSCursor.currentSystem
            let appearance = captureCursorAppearance(system)
            let mintPixels = appearance.mintPixels
            let whitePixels = appearance.whitePixels
            let custom = appearance.custom
            let expected = step != 8
            let preserved = foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier
            let position = NSEvent.mouseLocation
            let inside = NSMouseInRect(position, panel.frame, false)
            let pointerStable = position == initialMouse
            environmentStable = environmentStable && pointerStable && preserved
            let trackingUpdates = view.trackingAreas.contains {
                $0.options.contains(.cursorUpdate) && $0.options.contains(.activeInKeyWindow)
                    && !$0.options.contains(.activeAlways)
            }
            let baselineMatch = sameCursor(cursorPixels(system), baseline)
            let leaseActive = regionCursorLease != nil
            let leasePublished = regionCursorLease?.published ?? false
            let pass =
                system != nil && trackingUpdates && pointerStable && custom == expected && preserved
                && (!expected || inside) && (expected || baselineMatch) && panel.isKeyWindow == expected
                && !panel.isMainWindow && panel.styleMask.contains(.nonactivatingPanel) && leaseActive == expected
                && (!expected || leasePublished)
            rows.append([
                "leaseActive": leaseActive, "leasePublished": leasePublished,
                "leaseUpdates": regionCursorLease?.updates ?? 0, "trackingCursorUpdates": trackingUpdates,
                "pointerStable": pointerStable, "pointer": NSStringFromPoint(position),
                "initialPointer": NSStringFromPoint(initialMouse), "panelFrame": NSStringFromRect(panel.frame),
                "stage": stages[step], "pass": pass, "customSystemCursor": custom,
                "restoredMatchesBaseline": baselineMatch, "mintPixels": mintPixels, "whitePixels": whitePixels,
                "systemSize": NSStringFromSize(system?.image.size ?? .zero), "foregroundPreserved": preserved,
                "panelKey": panel.isKeyWindow, "panelMain": panel.isMainWindow, "pointerInside": inside,
                "active": NSApplication.shared.isActive, "baselinePID": Int(foreground),
                "frontPID": Int(NSWorkspace.shared.frontmostApplication?.processIdentifier ?? -1),
                "helperPID": Int(getpid()),
            ])
            step += 1
            phaseStarted = ProcessInfo.processInfo.systemUptime
            if step == stages.count {
                timer.invalidate()
                dismissRegionPanels(shown)
                let safety = safetyChecks()
                environmentStable =
                    environmentStable && NSEvent.mouseLocation == initialMouse
                    && foreground == NSWorkspace.shared.frontmostApplication?.processIdentifier
                let ok =
                    rows.count == 8 && rows.allSatisfy { $0["pass"] as? Bool == true } && outcomes == [completion]
                    && safety.allSatisfy { $0["pass"] as? Bool == true }
                let startupProbe: [String: Any] = bootstrapProbe ?? [:]
                let readyMilliseconds: Double = readyMs ?? -1
                let attemptMilliseconds = lease.firstAttemptAt.map { ($0 - lease.startedAt) * 1000 } ?? -1
                json([
                    "schema": 1, "contract": "mac-region-cursor-v2", "nonce": nonce, "completion": completion,
                    "status": environmentStable ? (ok ? "pass" : "fail") : "blocked",
                    "environmentStable": environmentStable,
                    "reason": environmentStable ? "" : "검사 중 포인터 또는 전경 앱이 변경됐습니다.", "checks": rows,
                    "safetyChecks": safety, "outcomes": outcomes, "productionPanels": true, "panelGeometry": geometry,
                    "bootstrapProbe": startupProbe, "readyMs": readyMilliseconds, "firstAttemptMs": attemptMilliseconds,
                    "preparationLimitMs": RegionCursorLease.preparationLimit * 1000,
                    "scope":
                        "actual full-screen transparent production panels/system cursor image; separate recorded100ms preparation probe, UI startup wait and first publication attempt; local view events only; no screen pixels/general clipboard/global input",
                ])
                exit(ok ? 0 : 12)
            }
        }
        RunLoop.main.add(timer, forMode: .common)
    }
}

final class ChoiceTarget: NSObject {
    let id: Int
    let done: (Int?) -> Void
    init(id: Int, done: @escaping (Int?) -> Void) {
        self.id = id
        self.done = done
    }
    @objc func pressed(_ sender: Any?) { done(id) }
}

var choiceTargets: [ChoiceTarget] = []
func showPicker(_ rows: [(Int, String)], done: @escaping (Int?) -> Void) {
    let panel = PassivePanel(
        contentRect: NSRect(x: 0, y: 0, width: 480, height: 460),
        styleMask: [.titled, .nonactivatingPanel, .utilityWindow], backing: .buffered, defer: false)
    panel.title = "캡처할 창 선택"
    panel.level = .statusBar
    panel.becomesKeyOnlyIfNeeded = true
    let stack = NSStackView()
    stack.orientation = .vertical
    stack.alignment = .leading
    stack.spacing = 6
    stack.edgeInsets = NSEdgeInsets(top: 16, left: 16, bottom: 16, right: 16)
    let label = NSTextField(labelWithString: "캡처할 창을 선택하십시오.")
    stack.addArrangedSubview(label)
    var settled = false
    func finish(_ id: Int?) {
        guard !settled else { return }
        settled = true
        escapeTimer?.invalidate()
        panel.orderOut(nil)
        done(id)
    }
    for (id, title) in rows {
        let target = ChoiceTarget(id: id, done: finish)
        choiceTargets.append(target)
        let button = NSButton(title: title, target: target, action: #selector(ChoiceTarget.pressed(_:)))
        button.bezelStyle = .rounded
        button.lineBreakMode = .byTruncatingTail
        stack.addArrangedSubview(button)
    }
    let cancel = ChoiceTarget(id: -1, done: { _ in finish(nil) })
    choiceTargets.append(cancel)
    let cancelButton = NSButton(title: "취소", target: cancel, action: #selector(ChoiceTarget.pressed(_:)))
    stack.addArrangedSubview(cancelButton)
    let scroll = NSScrollView(frame: NSRect(x: 0, y: 0, width: 480, height: 460))
    scroll.hasVerticalScroller = true
    scroll.scrollerStyle = .legacy
    for view in stack.arrangedSubviews {
        view.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        view.widthAnchor.constraint(equalTo: stack.widthAnchor, constant: -32).isActive = true
    }
    stack.frame = NSRect(
        x: 0, y: 0, width: scroll.contentSize.width, height: max(scroll.contentSize.height, stack.fittingSize.height))
    stack.autoresizingMask = [.width]
    scroll.documentView = stack
    scroll.tile()
    stack.setFrameSize(
        NSSize(width: scroll.contentSize.width, height: max(scroll.contentSize.height, stack.fittingSize.height)))
    stack.layoutSubtreeIfNeeded()
    scroll.contentView.scroll(to: NSPoint(x: 0, y: max(0, stack.frame.height - scroll.contentSize.height)))
    scroll.reflectScrolledClipView(scroll.contentView)
    panel.contentView = scroll
    panel.center()
    panel.orderFrontRegardless()
    watchEscape { finish(nil) }
}

guard let command = args.first else { fail(12, "명령이 필요합니다.") }

switch command {
case "encode-heic", "decode-image", "image-info":
    // 파일 변환은 화면 접근이나 앱 활성화 없이 수행한다. 디코드 전에 헤더 크기를 제한한다.
    let input = readImageInput()
    guard input.count <= 300 * 1024 * 1024,
        let source = CGImageSourceCreateWithData(input as CFData, nil),
        let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
        let width = properties[kCGImagePropertyPixelWidth] as? Int,
        let height = properties[kCGImagePropertyPixelHeight] as? Int,
        width > 0, height > 0, width <= 12000, height <= 12000,
        width * height * 4 <= 128 * 1024 * 1024
    else { fail(12, "이미지의 형식 또는 크기가 올바르지 않습니다.") }
    if command == "image-info" {
        json(["width": width, "height": height])
        exit(0)
    }
    let decodeOptions: [CFString: Any] = [
        kCGImageSourceCreateThumbnailFromImageAlways: true,
        kCGImageSourceCreateThumbnailWithTransform: true, kCGImageSourceThumbnailMaxPixelSize: max(width, height),
        kCGImageSourceShouldCacheImmediately: true,
    ]
    let decoded =
        command == "decode-image"
        ? CGImageSourceCreateThumbnailAtIndex(source, 0, decodeOptions as CFDictionary)
        : CGImageSourceCreateImageAtIndex(source, 0, [kCGImageSourceShouldCacheImmediately: true] as CFDictionary)
    guard let image = decoded else { fail(12, "이미지를 변환하지 못했습니다.") }
    let type = command == "encode-heic" ? "public.heic" : "public.png"
    let output = NSMutableData()
    guard let destination = CGImageDestinationCreateWithData(output, type as CFString, 1, nil)
    else { fail(12, "이 Mac에서는 선택한 이미지 형식으로 저장할 수 없습니다.") }
    let quality = Double(option("--quality") ?? "0.9") ?? -1
    guard quality.isFinite, quality >= 0, quality <= 1 else { fail(12, "저장 품질은 0~1 범위여야 합니다.") }
    CGImageDestinationAddImage(
        destination, image, [kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
    guard CGImageDestinationFinalize(destination) else { fail(12, "이미지 변환을 완료하지 못했습니다.") }
    FileHandle.standardOutput.write(output as Data)
    exit(0)
case "copy-image":
    // 약속된 데이터 공급자 대신 완성된 바이트를 넘겨 helper 종료 후에도 붙여넣을 수 있게 한다.
    // 화면 접근·앱 활성화·화면 기록 권한 요청은 하지 않는다.
    let copyStart = ProcessInfo.processInfo.systemUptime
    let png = readImageInput()
    let inputReady = ProcessInfo.processInfo.systemUptime
    guard let rep = NSBitmapImageRep(data: png), rep.pixelsWide > 0, rep.pixelsHigh > 0,
        rep.pixelsWide <= 12000, rep.pixelsHigh <= 12000,
        rep.pixelsWide * rep.pixelsHigh * 4 <= 128 * 1024 * 1024
    else { fail(12, "복사할 이미지 데이터를 변환하지 못했습니다.") }
    let decoded = ProcessInfo.processInfo.systemUptime
    guard let tiff = rep.tiffRepresentation else { fail(12, "복사할 이미지 데이터를 변환하지 못했습니다.") }
    let encoded = ProcessInfo.processInfo.systemUptime
    let board: NSPasteboard
    if let name = option("--pasteboard") {
        guard name.hasPrefix("local.personal.PickCanvas.fixture.") else { fail(12, "격리 검증 보드 이름이 올바르지 않습니다.") }
        board = NSPasteboard(name: NSPasteboard.Name(name))
    } else {
        board = .general
    }
    let item = NSPasteboardItem()
    guard item.setData(png, forType: .png), item.setData(tiff, forType: .tiff) else {
        fail(12, "복사할 이미지 형식을 준비하지 못했습니다.")
    }
    let editableToken = option("--editable-token")
    if let token = editableToken {
        guard token.utf8.count == 36, UUID(uuidString: token) != nil,
            item.setData(
                Data(token.utf8), forType: NSPasteboard.PasteboardType("local.personal.PickCanvas.editable-token"))
        else { fail(12, "편집 토큰 형식을 준비하지 못했습니다.") }
    }
    board.clearContents()
    guard board.writeObjects([item]) else { fail(12, "이미지를 클립보드에 전달하지 못했습니다.") }
    let published = ProcessInfo.processInfo.systemUptime
    json([
        "status": "pass", "width": rep.pixelsWide, "height": rep.pixelsHigh, "editableToken": editableToken ?? "",
        "formats": editableToken == nil
            ? ["public.png", "public.tiff"]
            : ["public.png", "public.tiff", "local.personal.PickCanvas.editable-token"],
        "timingsMs": [
            "stdin": (inputReady - copyStart) * 1000, "decode": (decoded - inputReady) * 1000,
            "tiff": (encoded - decoded) * 1000, "publish": (published - encoded) * 1000,
            "total": (published - copyStart) * 1000,
        ],
    ])
    exit(0)
case "bounds":
    let b = displayBounds()
    json(["x": b.minX, "y": b.minY, "w": b.width, "h": b.height])
    exit(0)
case "select-region":
    selectRegion()
case "cursor-gate":
    captureCursorGate()
case "freeze-gate":
    frozenRegionGate()
case "region-capture":
    frozenRegionCapture()
default:
    break
}

// 이하 명령은 화면 기록 권한이 필요하다. 권한 요청 대화상자는 시스템이 한 번 띄우고 이번 캡처는 실패로 알린다.
if (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool == true {
    fail(13, "Mac 잠금으로 캡처를 취소했습니다.")
}
requirePermission()

func windowRows(_ content: SCShareableContent) -> [(SCWindow, String)] {
    content.windows.filter {
        $0.frame.width > 40 && $0.frame.height > 40 && $0.isOnScreen && ($0.title ?? "").isEmpty == false
    }
    .map { ($0, "\($0.owningApplication?.applicationName ?? "") — \($0.title ?? "")") }
}

// premultiplied RGBA, 위→아래, 앞에 int32 LE 너비·높이.
func writeRaw(_ image: CGImage, to path: String) throws {
    let w = image.width
    let h = image.height
    guard w > 0, h > 0, w <= 12000, h <= 12000, w * h * 4 <= 128 * 1024 * 1024 else { fail(12, "캡처 크기가 제한을 초과했습니다.") }
    var pixels = [UInt8](repeating: 0, count: w * h * 4)
    let space = CGColorSpace(name: CGColorSpace.sRGB)!
    let ok = pixels.withUnsafeMutableBytes { buffer -> Bool in
        guard
            let context = CGContext(
                data: buffer.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4, space: space,
                bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
        else { return false }
        context.draw(image, in: CGRect(x: 0, y: 0, width: w, height: h))
        return true
    }
    guard ok else { fail(12, "픽셀 변환에 실패했습니다.") }
    var header = Data()
    var wl = Int32(w).littleEndian
    var hl = Int32(h).littleEndian
    header.append(Data(bytes: &wl, count: 4))
    header.append(Data(bytes: &hl, count: 4))
    header.append(Data(pixels))
    try header.write(to: URL(fileURLWithPath: path), options: .atomic)
}

func mouseDisplayID() -> CGDirectDisplayID {
    let p = NSEvent.mouseLocation
    let screen = NSScreen.screens.first { NSMouseInRect(p, $0.frame, false) } ?? NSScreen.main
    return (screen?.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber)?.uint32Value
        ?? CGMainDisplayID()
}

switch command {
case "windows":
    run {
        let rows = windowRows(try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)).map
        { (w, title) -> [String: Any] in
            [
                "id": Int(w.windowID), "title": title, "x": w.frame.minX, "y": w.frame.minY, "w": w.frame.width,
                "h": w.frame.height,
            ]
        }
        if rows.isEmpty { fail(11, "캡처할 수 있는 창이 없습니다.") }
        json(rows)
    }
case "pick-window":
    run {
        let rows = windowRows(try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)).map
        { (Int($0.0.windowID), $0.1) }
        if rows.isEmpty { fail(11, "캡처할 수 있는 창이 없습니다.") }
        let selected: Int? = await withCheckedContinuation { continuation in
            DispatchQueue.main.async { showPicker(rows) { continuation.resume(returning: $0) } }
        }
        guard let id = selected else { fail(13, "취소되었습니다.") }
        print(id)
    }
case "capture":
    guard let kind = option("--kind"), let out = option("--out") else { fail(12, "--kind와 --out이 필요합니다.") }
    run {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        let configuration = SCStreamConfiguration()
        configuration.showsCursor = false
        configuration.captureResolution = .nominal
        let filter: SCContentFilter
        switch kind {
        case "display", "rect":
            let id = kind == "display" ? mouseDisplayID() : nil
            var display: SCDisplay?
            var rect: CGRect?
            if kind == "rect" {
                let parts = (option("--rect") ?? "").split(separator: ",").compactMap { Double($0) }
                guard parts.count == 4, parts[2] >= 1, parts[3] >= 1 else { fail(12, "--rect x,y,w,h가 필요합니다.") }
                let r = CGRect(x: parts[0], y: parts[1], width: parts[2], height: parts[3])
                display =
                    content.displays.first { CGDisplayBounds($0.displayID).contains(CGPoint(x: r.midX, y: r.midY)) }
                    ?? content.displays.first { CGDisplayBounds($0.displayID).intersects(r) }
                if let d = display {
                    let b = CGDisplayBounds(d.displayID)
                    rect = r.intersection(b).offsetBy(dx: -b.minX, dy: -b.minY)
                }
            } else {
                display = content.displays.first { $0.displayID == id } ?? content.displays.first
            }
            guard let d = display else { fail(11, "캡처할 화면을 찾을 수 없습니다.") }
            filter = SCContentFilter(display: d, excludingWindows: [])
            let plan = try capturePlan(
                size: filter.contentRect.size, scale: outputScale(CGFloat(filter.pointPixelScale)), region: rect)
            if rect != nil { configuration.sourceRect = plan.sourceRect }
            configuration.width = plan.width
            configuration.height = plan.height
        case "window":
            guard let idText = option("--id"), let id = UInt32(idText),
                let window = content.windows.first(where: { $0.windowID == id })
            else { fail(11, "요청한 창을 찾을 수 없습니다.") }
            filter = SCContentFilter(desktopIndependentWindow: window)
            let plan = try capturePlan(
                size: filter.contentRect.size, scale: outputScale(CGFloat(filter.pointPixelScale)))
            configuration.width = plan.width
            configuration.height = plan.height
            configuration.ignoreShadowsSingleWindow = true
        default:
            fail(12, "알 수 없는 --kind: \(kind)")
        }
        let image = try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: configuration)
        guard image.width == configuration.width, image.height == configuration.height else {
            fail(12, "요청한 픽셀 크기로 캡처하지 못했습니다.")
        }
        try writeRaw(image, to: out)
    }
default:
    fail(12, "알 수 없는 명령: \(command)")
}
