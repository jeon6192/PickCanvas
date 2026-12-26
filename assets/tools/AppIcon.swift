import AppKit
import ImageIO
import UniformTypeIdentifiers

// 창·NSApplication 없이 같은 원본 도형을 PNG·PDF·SVG로 렌더한다.
let destination = URL(
    fileURLWithPath: CommandLine.arguments.dropFirst().first ?? "docs/TEMP_graphite-20261016/asset-build",
    isDirectory: true)
let iconset = destination.appendingPathComponent("AppIcon.iconset", isDirectory: true)
try FileManager.default.createDirectory(at: iconset, withIntermediateDirectories: true)

func color(_ hex: UInt32) -> CGColor {
    CGColor(
        srgbRed: CGFloat((hex >> 16) & 255) / 255, green: CGFloat((hex >> 8) & 255) / 255,
        blue: CGFloat(hex & 255) / 255, alpha: 1)
}
let ivory = color(0xF1F6FF)
let mint = color(0x7DE5C7)
let midnight = color(0x122747)

// 32 단위 격자: 열린 캔버스 C와 안쪽에서 집어 드는 포인터다.
func drawMark(_ context: CGContext, frame: CGColor, pointer: CGColor, small: Bool = false) {
    context.setStrokeColor(frame)
    context.setLineWidth(small ? 3.6 : 3.2)
    context.setLineCap(.round)
    context.setLineJoin(.round)
    context.move(to: CGPoint(x: 25, y: 10))
    context.addLine(to: CGPoint(x: 25, y: 8))
    context.addCurve(to: CGPoint(x: 22, y: 5), control1: CGPoint(x: 25, y: 6.34), control2: CGPoint(x: 23.66, y: 5))
    context.addLine(to: CGPoint(x: 8, y: 5))
    context.addCurve(to: CGPoint(x: 5, y: 8), control1: CGPoint(x: 6.34, y: 5), control2: CGPoint(x: 5, y: 6.34))
    context.addLine(to: CGPoint(x: 5, y: 24))
    context.addCurve(to: CGPoint(x: 8, y: 27), control1: CGPoint(x: 5, y: 25.66), control2: CGPoint(x: 6.34, y: 27))
    context.addLine(to: CGPoint(x: 13, y: 27))
    context.strokePath()
    context.setFillColor(pointer)
    context.move(to: CGPoint(x: 14, y: 13))
    context.addLine(to: CGPoint(x: 27, y: 19))
    context.addLine(to: CGPoint(x: 21, y: 21))
    context.addLine(to: CGPoint(x: 19, y: 27))
    context.closePath()
    context.fillPath()
}

func png(_ pixels: Int, draw: (CGContext) -> Void) throws -> Data {
    guard
        let context = CGContext(
            data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: pixels * 4,
            space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
    else { throw NSError(domain: "PickCanvas.Icon", code: 1) }
    context.translateBy(x: 0, y: CGFloat(pixels))
    context.scaleBy(x: CGFloat(pixels) / 1024, y: -CGFloat(pixels) / 1024)
    draw(context)
    guard let bitmap = context.makeImage(), let data = CFDataCreateMutable(nil, 0),
        let output = CGImageDestinationCreateWithData(data, UTType.png.identifier as CFString, 1, nil)
    else { throw NSError(domain: "PickCanvas.Icon", code: 2) }
    CGImageDestinationAddImage(output, bitmap, nil)
    guard CGImageDestinationFinalize(output) else { throw NSError(domain: "PickCanvas.Icon", code: 3) }
    return data as Data
}

func render(_ pixels: Int) throws -> Data {
    try png(pixels) { context in
        let tile = CGPath(
            roundedRect: CGRect(x: 96, y: 96, width: 832, height: 832), cornerWidth: 184, cornerHeight: 184,
            transform: nil)
        context.addPath(tile)
        context.setFillColor(midnight)
        context.fillPath()
        context.saveGState()
        context.addPath(tile)
        context.clip()
        let gradient = CGGradient(
            colorsSpace: CGColorSpace(name: CGColorSpace.sRGB)!,
            colors: [color(0x245CB0), color(0x173458), color(0x5A3668)] as CFArray, locations: [0, 0.55, 1])!
        context.drawLinearGradient(gradient, start: CGPoint(x: 100, y: 100), end: CGPoint(x: 920, y: 920), options: [])
        context.restoreGState()
        if pixels > 32 {
            context.addPath(
                CGPath(
                    roundedRect: CGRect(x: 98, y: 98, width: 828, height: 828), cornerWidth: 182, cornerHeight: 182,
                    transform: nil))
            context.setStrokeColor(color(0x83B0EA))
            context.setLineWidth(3)
            context.strokePath()
        }
        context.translateBy(x: 144, y: 128)
        context.scaleBy(x: 23, y: 23)
        drawMark(context, frame: ivory, pointer: mint, small: pixels <= 32)
    }
}

for size in [16, 32, 128, 256, 512] {
    try render(size).write(to: iconset.appendingPathComponent("icon_\(size)x\(size).png"))
    try render(size * 2).write(to: iconset.appendingPathComponent("icon_\(size)x\(size)@2x.png"))
}
try render(1024).write(to: destination.appendingPathComponent("AppIcon.png"))

var mediaBox = CGRect(x: 0, y: 0, width: 32, height: 32)
guard let pdf = CGContext(destination.appendingPathComponent("BrandMark.pdf") as CFURL, mediaBox: &mediaBox, nil) else {
    throw NSError(domain: "PickCanvas.Icon", code: 4)
}
pdf.beginPDFPage(nil)
pdf.translateBy(x: 0, y: 32)
pdf.scaleBy(x: 1, y: -1)
drawMark(pdf, frame: ivory, pointer: ivory)
pdf.endPDFPage()
pdf.closePDF()

let svg = """
    <svg xmlns="http://www.w3.org/2000/svg" width="32" height="32" viewBox="0 0 32 32">
      <title>PickCanvas</title>
      <path d="M25 10V8C25 6.34 23.66 5 22 5H8C6.34 5 5 6.34 5 8V24C5 25.66 6.34 27 8 27H13" fill="none" stroke="#F1F6FF" stroke-width="3.2" stroke-linecap="round" stroke-linejoin="round"/>
      <path d="M14 13L27 19L21 21L19 27Z" fill="#F1F6FF"/>
    </svg>
    """
try svg.write(to: destination.appendingPathComponent("BrandMark.svg"), atomically: true, encoding: .utf8)
print(destination.path)
