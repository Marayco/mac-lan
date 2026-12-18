import Foundation
import AppKit
import ApplicationServices
import Darwin
import ScreenCaptureKit
import CoreGraphics
import CoreMedia
import CoreImage
import VideoToolbox
import ImageIO
import UniformTypeIdentifiers
import CoreAudio
import IOKit
import AVFoundation

// The MacBook's speakers stay silent while Windows plays the stream. The previous mute state
// is restored on every normal exit path, including SIGTERM.
var mutedOutput = AudioObjectID(0)
func muteAddress() -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress(mSelector:kAudioDevicePropertyMute,mScope:kAudioDevicePropertyScopeOutput,mElement:kAudioObjectPropertyElementMain)
}
func muteMacOutput() {
    var device = AudioObjectID(0), size = UInt32(MemoryLayout<AudioObjectID>.size)
    var address = AudioObjectPropertyAddress(mSelector:kAudioHardwarePropertyDefaultOutputDevice,mScope:kAudioObjectPropertyScopeGlobal,mElement:kAudioObjectPropertyElementMain)
    guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject),&address,0,nil,&size,&device) == noErr, device != 0 else { return }
    var mute = muteAddress()
    guard AudioObjectHasProperty(device,&mute) else { return }
    var current = UInt32(0), length = UInt32(MemoryLayout<UInt32>.size)
    guard AudioObjectGetPropertyData(device,&mute,0,nil,&length,&current) == noErr, current == 0 else { return }
    var on = UInt32(1)
    if AudioObjectSetPropertyData(device,&mute,0,nil,length,&on) == noErr { mutedOutput = device }
}
func restoreMacOutput() {
    guard mutedOutput != 0 else { return }
    var mute = muteAddress(), off = UInt32(0)
    _ = AudioObjectSetPropertyData(mutedOutput,&mute,0,nil,UInt32(MemoryLayout<UInt32>.size),&off)
    mutedOutput = 0
}

// Pure lease model; --self-test never queries permissions, captures, or posts events.
struct Lease {
    var deadline: TimeInterval = 0
    var active = false
    mutating func update(_ active: Bool, now: TimeInterval) { self.active = active; deadline = now + 0.85 }
    func valid(now: TimeInterval) -> Bool { active && now < deadline }
    mutating func release() { active = false; deadline = 0 }
}

// CGEvent does not infer multi-clicks from successive synthetic button events.
// Keep the down count on its matching up and drag; invalidate the next click
// after movement, a different button/modifier, or a control-session boundary.
struct ClickSequence {
    var button: Int?
    var origin = CGPoint.zero
    var time: TimeInterval = 0
    var flags: UInt64 = 0
    var count: Int64 = 0
    var held: [Int:Int64] = [:]
    static let tolerance: CGFloat = 4

    mutating func move(to point: CGPoint) {
        if abs(point.x-origin.x)>Self.tolerance || abs(point.y-origin.y)>Self.tolerance { button=nil }
    }
    mutating func down(_ b: Int, at point: CGPoint, time: TimeInterval, interval: TimeInterval, flags: UInt64) -> Int64 {
        move(to:point)
        let follows = held.isEmpty && button==b && self.flags==flags && time>=self.time && time-self.time<=interval
        count = follows && count<Int64.max ? count+1 : 1
        button=held.isEmpty ? b : nil;origin=point;self.time=time;self.flags=flags;held[b]=count
        return count
    }
    mutating func up(_ b: Int) -> Int64 { held.removeValue(forKey:b) ?? 1 }
    mutating func reset() { self=ClickSequence() }
}

func mouseButtonEvent(_ b: Int, down: Bool, point: CGPoint, flags: CGEventFlags, count: Int64) -> CGEvent? {
    let button:CGMouseButton=b==0 ? .left : b==2 ? .right : .center
    let type:CGEventType=b==0 ? (down ? .leftMouseDown:.leftMouseUp) : b==2 ? (down ? .rightMouseDown:.rightMouseUp) : (down ? .otherMouseDown:.otherMouseUp)
    let event=CGEvent(mouseEventSource:nil,mouseType:type,mouseCursorPosition:point,mouseButton:button)
    event?.flags=flags
    event?.setIntegerValueField(.mouseEventClickState,value:count)
    return event
}

func status(_ message: String, paused: Bool = false) {
    let value: [String: Any] = ["type": "status", "message": message, "paused": paused]
    if let b = try? JSONSerialization.data(withJSONObject: value) { try? FileHandle.standardError.write(contentsOf:b + Data([10])) }
}
func jsonStatus(_ value: [String: Any]) {
    if let b = try? JSONSerialization.data(withJSONObject: value) { try? FileHandle.standardError.write(contentsOf:b + Data([10])) }
}
func die(_ message: String) -> Never { status(message, paused: true); exit(1) }
// Restarts of a capture that macOS stopped, per minute, before the session is given up.
let restartLimit = 12
// Free space on the volume holding the user's files, in GB; nil when it cannot be read.
func freeDiskGB() -> Double? {
    let values = try? URL(fileURLWithPath: NSHomeDirectory()).resourceValues(forKeys: [.volumeAvailableCapacityKey])
    return values?.volumeAvailableCapacity.map { Double($0) / 1_000_000_000 }
}
func restartNote(freeGB: Double?) -> String {
    guard let freeGB, freeGB < 20 else { return "macOS stopped the screen capture; mac-lan started it again" }
    return "macOS stopped the screen capture, most likely because the Mac's disk is almost full (\(Int(freeGB)) GB free). mac-lan started it again; free up space on the Mac to stop these pauses"
}
func now() -> TimeInterval { ProcessInfo.processInfo.systemUptime }
func mouseWheelEvent(delta:Int,point:CGPoint,flags:CGEventFlags) -> CGEvent? {
    guard delta >= -2400 && delta <= 2400 else { return nil }
    let event=CGEvent(scrollWheelEvent2Source:nil,units:.pixel,wheelCount:1,wheel1:Int32(delta),wheel2:0,wheel3:0)
    // Retain the existing distance while identifying the event as a discrete
    // mouse wheel. Pixel events otherwise advertise continuous trackpad input.
    event?.setIntegerValueField(.scrollWheelEventIsContinuous,value:0)
    event?.location=point
    event?.flags=flags
    return event
}
func validCaptureFPS(_ value: Int) -> Bool { value == 60 }
func desktopCaptureDimensions(width: Int, sourceWidth: Double, sourceHeight: Double, pointPixelScale: Double) -> (width: Int, height: Int) {
    let sourcePixelsWide = max(1, sourceWidth * pointPixelScale)
    let sourcePixelsHigh = max(1, sourceHeight * pointPixelScale)
    let ratio = min(1.0, min(Double(min(1920, width)) / sourcePixelsWide, 2160 / sourcePixelsHigh))
    return (max(2, Int(sourcePixelsWide * ratio) / 2 * 2), max(2, Int(sourcePixelsHigh * ratio) / 2 * 2))
}
// Optional "fit" mode: Windows asks for a Mac desktop shaped like its own view, so the picture
// fills the screen without bars. The helper creates a virtual display of that size and mirrors
// the Mac's real displays to it, which gives the whole desktop that shape. The display belongs
// to this process and disappears when it exits, restoring the Mac's own arrangement.
// CGVirtualDisplay is not public API; it is reached only through the Objective-C runtime, and
// when any part is missing or fails, capture continues on the Mac's normal display.
func parseFit(_ argument: String) -> (width: Int, height: Int)? {
    guard argument.hasPrefix("fit=") else { return nil }
    let parts = argument.dropFirst(4).split(separator: "x", omittingEmptySubsequences: false)
    guard parts.count == 2, let width = Int(parts[0]), let height = Int(parts[1]),
          width >= 1024, width <= 3840, height >= 600, height <= 2160, width % 2 == 0, height % 2 == 0 else { return nil }
    return (width, height)
}
func onlineDisplays() -> [CGDirectDisplayID] {
    var count: UInt32 = 0
    CGGetOnlineDisplayList(0, nil, &count)
    var list = [CGDirectDisplayID](repeating: 0, count: Int(count))
    CGGetOnlineDisplayList(count, &list, &count)
    return Array(list.prefix(Int(count)))
}
final class VirtualDisplay {
    let id: CGDirectDisplayID
    let width: Int, height: Int
    private let display: NSObject // keeps the display alive
    private init(id: CGDirectDisplayID, width: Int, height: Int, display: NSObject) { self.id = id; self.width = width; self.height = height; self.display = display }
    static func create(width: Int, height: Int) -> VirtualDisplay? {
        guard let descriptorClass = NSClassFromString("CGVirtualDisplayDescriptor") as? NSObject.Type,
              let settingsClass = NSClassFromString("CGVirtualDisplaySettings") as? NSObject.Type,
              let modeClass: AnyClass = NSClassFromString("CGVirtualDisplayMode"),
              let displayClass: AnyClass = NSClassFromString("CGVirtualDisplay") else { return nil }
        let initMode = NSSelectorFromString("initWithWidth:height:refreshRate:")
        let initDisplay = NSSelectorFromString("initWithDescriptor:")
        let apply = NSSelectorFromString("applySettings:")
        guard class_respondsToSelector(modeClass, initMode), class_respondsToSelector(displayClass, initDisplay), class_respondsToSelector(displayClass, apply),
              let modeInit = class_getMethodImplementation(modeClass, initMode),
              let applyImplementation = class_getMethodImplementation(displayClass, apply) else { return nil }
        // One pixel per point. The picture is streamed at this size, so drawing the desktop at
        // twice it made the Mac render four times the pixels (and scale them for its own screen
        // and again for the stream) for nothing the viewer could show: measured on an M3, frames
        // took 13-19 ms to encode in that mode against 10-12 ms without it.
        let descriptor = descriptorClass.init()
        descriptor.setValue("mac-lan Display", forKey: "name")
        descriptor.setValue(NSNumber(value: UInt32(width)), forKey: "maxPixelsWide")
        descriptor.setValue(NSNumber(value: UInt32(height)), forKey: "maxPixelsHigh")
        let diagonal = 609.6, ratio = Double(width) / Double(height) // a 24-inch panel of this shape
        let millimetersHigh = diagonal / (1 + ratio * ratio).squareRoot()
        descriptor.setValue(NSValue(size: NSSize(width: millimetersHigh * ratio, height: millimetersHigh)), forKey: "sizeInMillimeters")
        descriptor.setValue(NSNumber(value: UInt32(0x4D4C)), forKey: "vendorID")
        descriptor.setValue(NSNumber(value: UInt32(0x0001)), forKey: "productID")
        descriptor.setValue(NSNumber(value: UInt32(1)), forKey: "serialNum")
        descriptor.setValue(DispatchQueue.main, forKey: "queue")
        typealias ModeInit = @convention(c) (AnyObject, Selector, UInt, UInt, Double) -> Unmanaged<AnyObject>?
        typealias Apply = @convention(c) (AnyObject, Selector, AnyObject) -> Bool
        guard let allocatedMode = (modeClass as AnyObject).perform(NSSelectorFromString("alloc"))?.takeUnretainedValue(),
              let mode = unsafeBitCast(modeInit, to: ModeInit.self)(allocatedMode, initMode, UInt(width), UInt(height), 60)?.takeRetainedValue() else { return nil }
        let settings = settingsClass.init()
        settings.setValue(NSNumber(value: UInt32(0)), forKey: "hiDPI")
        settings.setValue([mode], forKey: "modes")
        guard let allocatedDisplay = (displayClass as AnyObject).perform(NSSelectorFromString("alloc"))?.takeUnretainedValue(),
              let display = allocatedDisplay.perform(initDisplay, with: descriptor)?.takeRetainedValue() as? NSObject,
              unsafeBitCast(applyImplementation, to: Apply.self)(display, apply, settings),
              let id = (display.value(forKey: "displayID") as? NSNumber)?.uint32Value, id != 0 else { return nil }
        return VirtualDisplay(id: id, width: width, height: height, display: display)
    }
    // Waits until macOS has brought the display online with the requested size and every other
    // display mirrors it. False means the Mac did not take the shape; the caller then drops it.
    func settle() async -> Bool {
        var asked = false
        for _ in 0..<40 {
            try? await Task.sleep(nanoseconds: 150_000_000)
            let all = onlineDisplays()
            guard all.contains(id) else { continue }
            let bounds = CGDisplayBounds(id)
            let others = all.filter { $0 != id }
            let mirrored = others.allSatisfy { CGDisplayMirrorsDisplay($0) == id }
            if Int(bounds.width) == width, Int(bounds.height) == height, mirrored, CGDisplayIsMain(id) != 0 { return true }
            if !mirrored, !asked {
                asked = true
                var configuration: CGDisplayConfigRef?
                if CGBeginDisplayConfiguration(&configuration) == .success, let configuration {
                    for other in others { CGConfigureDisplayMirrorOfDisplay(configuration, other, id) }
                    CGCompleteDisplayConfiguration(configuration, .forSession)
                }
            }
        }
        return false
    }
}
func existingPermissions() -> Bool {
    let screen = CGPreflightScreenCaptureAccess(), input = AXIsProcessTrusted()
    status("Existing permissions: Screen Recording \(screen ? "granted" : "missing"); Accessibility \(input ? "granted" : "missing - viewing only"). No permission request made.")
    return screen
}
func shareable() async throws -> SCShareableContent {
    try await SCShareableContent.excludingDesktopWindows(true, onScreenWindowsOnly: true)
}

// At most one scheduled main-queue drain and 32 pending input messages.
// Lease time starts on receipt, never when a delayed main queue processes it.
// Pressure drops input and releases control; it never ends the video stream.
enum InputFailure { case overflow, invalid, closed }
final class InputMailbox {
    let lock=NSLock()
    var messages:[([String:Any],TimeInterval)]=[]
    var scheduled=false,failed=false
    var failureReason=InputFailure.invalid
    let receive:([String:Any],TimeInterval)->Void
    let failure:(InputFailure)->Void
    init(receive:@escaping([String:Any],TimeInterval)->Void,failure:@escaping(InputFailure)->Void){self.receive=receive;self.failure=failure}
    func push(_ message:[String:Any],received:TimeInterval) {
        lock.lock()
        if failed { lock.unlock();return }
        let type = message["type"] as? String
        if type == "release" { messages.removeAll() }
        if type == "move", let last = messages.last, last.0["type"] as? String == "move" {
            // Only the newest absolute pointer position matters, so a high-polling
            // mouse coalesces instead of spending the bounded mailbox.
            messages[messages.count-1] = (message,received)
        } else if messages.count>=32 {
            messages.removeAll(); failed=true; failureReason = .overflow
        } else {
            messages.append((message,received))
        }
        let schedule = !scheduled
        scheduled=true;lock.unlock()
        if schedule { DispatchQueue.main.async { self.drain() } }
    }
    func fail(_ reason:InputFailure){lock.lock();if !failed {failed=true;failureReason=reason};messages.removeAll();let schedule = !scheduled;scheduled=true;lock.unlock();if schedule { DispatchQueue.main.async { self.drain() } }}
    func drain(){
        lock.lock()
        let bad=failed, reason=failureReason, batch=messages
        messages.removeAll()
        // Pressure and a protocol fault are reported once; the engine decides whether
        // to pause control. A closed pipe exits anyway. A push that arrives while this
        // batch is delivered schedules its own drain.
        failed=false
        scheduled=false
        lock.unlock()
        if bad { failure(reason) } else { for (message,received) in batch { receive(message,received) } }
    }
}

struct CursorRaster: Equatable {
    var pixels: Data
    var width: Int
    var height: Int
    var bytesPerRow: Int
    var size: CGSize
    var hotSpot: CGPoint
}

struct CursorEncodingCache {
    private var previous: CursorRaster?
    mutating func encodeIfChanged(_ raster: CursorRaster, encode: () -> Data?) -> Data? {
        guard previous != raster else { return nil }
        guard let png=encode(), !png.isEmpty, png.count<40_000 else { return nil }
        // Failed encodes must remain eligible for retry on the next tick.
        previous=raster
        return png
    }
}

func lidClosed() -> Bool {
    let root = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("IOPMrootDomain"))
    guard root != 0 else { return false }
    defer { IOObjectRelease(root) }
    return IORegistryEntryCreateCFProperty(root, "AppleClamshellState" as CFString, kCFAllocatorDefault, 0)?.takeRetainedValue() as? Bool == true
}

// ScreenCaptureKit can take 15 seconds to reject audio during a closed-lid
// launch. Give sound its own stream so that startup and failure leave video live.
final class DesktopSound: NSObject, SCStreamDelegate {
    @MainActor private var current: SCStream?
    @MainActor private var filter: SCContentFilter?
    @MainActor private weak var output: SCStreamOutput?
    @MainActor private var recentStops: [TimeInterval] = []

    @MainActor func start(filter: SCContentFilter, output: SCStreamOutput) async {
        self.filter = filter
        self.output = output
        muteMacOutput()
        // A closed-lid Mac may still serve video while its audio device is asleep.
        // Limit the wake request to startup, including one retry of SCStream's
        // audio-start failure. caffeinate exits on its own if the helper exits.
        let wake = Process()
        wake.executableURL = URL(fileURLWithPath: "/usr/bin/caffeinate")
        wake.arguments = ["-du", "-t", "35"]
        try? wake.run()
        defer { if wake.isRunning { wake.terminate() } }
        let config = SCStreamConfiguration()
        config.width = 16; config.height = 16
        config.minimumFrameInterval = CMTime(value: 1, timescale: 1)
        config.capturesAudio = true; config.sampleRate = 48_000; config.channelCount = 2
        config.excludesCurrentProcessAudio = true
        for attempt in 0..<2 {
            let stream = SCStream(filter: filter, configuration: config, delegate: self)
            current = stream
            do {
                try stream.addStreamOutput(output, type: .audio, sampleHandlerQueue: DispatchQueue(label: "mac-lan.audio", qos: .userInteractive))
                try await stream.startCapture()
                if current === stream { muteMacOutput() }
                return
            } catch {
                guard current === stream else { return }
                current = nil
                let failure = error as NSError
                if failure.domain != SCStreamErrorDomain || failure.code != -3818 { break }
            }
            if attempt == 0 { try? await Task.sleep(nanoseconds: 500_000_000) }
        }
        status("Mac sound unavailable; desktop video continues")
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        Task { @MainActor in
            guard self.current === stream else { return }
            self.current = nil
            // The viewer still owns the audio route until this helper exits.
            let now = ProcessInfo.processInfo.systemUptime
            self.recentStops = self.recentStops.filter { now - $0 < 60 }
            guard self.recentStops.count < 3, let filter = self.filter, let output = self.output else {
                status("Mac sound unavailable; desktop video continues")
                return
            }
            self.recentStops.append(now)
            status("Reconnecting Mac sound")
            try? await Task.sleep(nanoseconds: 500_000_000)
            await self.start(filter: filter, output: output)
        }
    }
}

final class Engine: NSObject, SCStreamOutput, SCStreamDelegate {
    let desktopSound = DesktopSound()
    var stream: SCStream?
    // What the running stream was built from, so it can be started again; see restartCapture.
    var captureFilter: SCContentFilter?
    var captureConfig: SCStreamConfiguration?
    var restarts: [TimeInterval] = []
    var selected: SCWindow?
    var owner: pid_t = 0
    var windowID: CGWindowID = 0
    var frame = CGRect.zero
    var displayID: CGDirectDisplayID = CGMainDisplayID()
    // Set when Windows asked for a desktop shaped like its view; see VirtualDisplay.
    var fit: (width: Int, height: Int)?
    var virtualDisplay: VirtualDisplay?
    var lease = Lease()
    var keys = Set<CGKeyCode>(), buttons = Set<Int>()
    var point = CGPoint.zero
    var clicks = ClickSequence()
    var watchdog: Timer?
    var watchdogGrace = now()
    var paused = false
    var lastControlState = ""
    var currentGeneration: UInt64 = 0
    var revokedGeneration: UInt64 = 0
    var mailbox: InputMailbox?
    var announcedCodec = ""
    var lastAlive:TimeInterval = 0
    let stateLock = NSLock()
    var view = false
    // Frames handed to the encoder and not yet written out. Two may overlap: with only one, any
    // frame that took longer than a sixtieth of a second to encode cost the next captured frame.
    var inFlight = 0
    var encodeStarts: [Int: TimeInterval] = [:]
    var encodeToken = 0
    var encoder: VTCompressionSession?
    var sequence: UInt32 = 0
    var outputLock = NSLock()
    var ci = CIContext(options: [.cacheIntermediates: false])
    var mode = "h264"
    var quality = 0.7
    var width = 0, height = 0, fps = 60, bitrate = 8
    var forceKeyframe = false
    // Caps Lock is a lock state, not a held key: a synthetic key 57 press does not toggle it,
    // so the helper tracks it and applies it to the events it posts.
    var capsLock = CGEventSource.flagsState(.combinedSessionState).contains(.maskAlphaShift)
    var cursorEncoding = CursorEncodingCache()
    // The newest captured image, so a keyframe request can be answered while the screen is still;
    // ScreenCaptureKit sends no frames for an unchanged screen.
    var lastImage: CVImageBuffer?
    var lastEncoded = CMTime.zero

    func start(id: CGWindowID, maxWidth: Int, fps: Int, quality: Int, codec: String, bitrate: Int) async throws {
        self.windowID = id; self.fps = fps; self.quality = Double(quality)/100; self.mode = codec; self.bitrate = bitrate
        if id == 0, let fit {
            if let created = VirtualDisplay.create(width: fit.width, height: fit.height) {
                virtualDisplay = created
                if await created.settle() {
                    displayID = created.id
                    status("Mac desktop matched to the Windows display: \(fit.width) x \(fit.height)")
                } else {
                    // Releasing it removes the display again; give macOS a moment to restore.
                    virtualDisplay = nil
                    try? await Task.sleep(nanoseconds: 1_500_000_000)
                    displayID = CGMainDisplayID()
                    status("The Mac could not take the Windows display's shape; showing its normal desktop")
                }
            } else {
                status("This macOS cannot create a matching display; showing the normal desktop")
            }
        }
        var content = try await shareable()
        // A display that has just appeared can take a moment to be listed.
        for _ in 0..<15 where id == 0 && !content.displays.contains(where: { $0.displayID == displayID }) {
            try? await Task.sleep(nanoseconds: 200_000_000)
            content = try await shareable()
        }
        let filter: SCContentFilter
        if id == 0 {
            guard let display = content.displays.first(where: {$0.displayID == displayID}) else { shutdown("Main Mac display unavailable") }
            frame = CGDisplayBounds(display.displayID)
            filter = SCContentFilter(display: display, excludingApplications: [], exceptingWindows: [])
        } else {
            guard let window = content.windows.first(where: {$0.windowID == id && $0.isOnScreen}) else { shutdown("Selected window closed; desktop fallback is prohibited") }
            selected = window; owner = window.owningApplication?.processID ?? 0
            guard owner != 0 else { shutdown("Selected window has no controllable owner") }
            frame = window.frame
            filter = SCContentFilter(desktopIndependentWindow: window)
        }
        if id == 0 {
            // Preserve the full display's proportions, including menu and Dock; never upscale source pixels.
            let dimensions = desktopCaptureDimensions(width: maxWidth, sourceWidth: Double(frame.width), sourceHeight: Double(frame.height), pointPixelScale: Double(filter.pointPixelScale))
            width = dimensions.width; height = dimensions.height
        } else {
            let pixels = Double(filter.pointPixelScale)
            let ratio = min(1.0,min(Double(maxWidth)/max(1,frame.width*pixels),2160/max(1,frame.height*pixels)))
            width = max(2,Int(frame.width*pixels*ratio)/2*2); height = max(2,Int(frame.height*pixels*ratio)/2*2)
        }
        guard height <= 2160, width <= 1920 else { shutdown("Capture dimensions exceed resource limit") }
        let config = SCStreamConfiguration()
        config.width = width; config.height = height
        config.preservesAspectRatio = true
        config.minimumFrameInterval = CMTime(value: 1, timescale: CMTimeScale(fps))
        // Keep the immediate Windows pointer; omit the delayed duplicate from video only.
        config.queueDepth = 3; config.showsCursor = false
        config.pixelFormat = codec == "h264" ? kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange : kCVPixelFormatType_32BGRA
        // Mac sound travels with the picture: 48 kHz stereo, without this helper's own output.
        let separateSound = audio && id == 0 && lidClosed()
        config.capturesAudio = audio && !separateSound; config.sampleRate = 48_000; config.channelCount = 2; config.excludesCurrentProcessAudio = true
        config.ignoreShadowsSingleWindow = true
        if codec == "h264" { setupEncoder() }
        else { jsonStatus(["type":"video","codec":"jpeg","width":width,"height":height,"fps":fps,"presentation":"fit"]) }
        captureFilter = filter; captureConfig = config
        try await openStream(filter: filter, config: config)
        if separateSound {
            Task { @MainActor in await self.desktopSound.start(filter: filter, output: self) }
        } else if audio { muteMacOutput() }
        // Input state and watchdog remain serialized on the main queue.
        DispatchQueue.main.async(execute: DispatchWorkItem {
            self.watchdog = Timer.scheduledTimer(timeInterval: 0.1, target: self, selector: #selector(self.tick), userInfo: nil, repeats: true)
            self.readInput()
        })
        status("Capture started; view only until Windows explicitly arms control")
    }

    func setupEncoder() {
        let spec: [CFString:Any] = [kVTVideoEncoderSpecification_RequireHardwareAcceleratedVideoEncoder: kCFBooleanTrue!,
                                  kVTVideoEncoderSpecification_EnableLowLatencyRateControl: kCFBooleanTrue!]
        let result = VTCompressionSessionCreate(allocator: kCFAllocatorDefault, width: Int32(width), height: Int32(height), codecType: kCMVideoCodecType_H264, encoderSpecification: spec as CFDictionary, imageBufferAttributes: nil, compressedDataAllocator: nil, outputCallback: { ref, source, result, flags, sample in
            guard let ref else { return }
            let engine = Unmanaged<Engine>.fromOpaque(ref).takeUnretainedValue()
            engine.stateLock.lock(); let started = engine.encodeStarts.removeValue(forKey: Int(bitPattern: source)) ?? now(); engine.stateLock.unlock()
            // Counted until the packet is written, so a slow pipe still holds new frames back.
            defer { engine.stateLock.lock(); engine.inFlight = max(0, engine.inFlight - 1); engine.stateLock.unlock() }
            guard result == noErr, !flags.contains(.frameDropped), let sample else { return }
            engine.encoded(sample, started: started)
        }, refcon: Unmanaged.passUnretained(self).toOpaque(), compressionSessionOut: &encoder)
        guard result == noErr, let encoder else { shutdown("Hardware H.264 unavailable (\(result)). Reconnect with JPEG diagnostic; no silent software fallback.") }
        let properties: [CFString:Any] = [
            kVTCompressionPropertyKey_RealTime: true,
            kVTCompressionPropertyKey_AllowFrameReordering: false,
            kVTCompressionPropertyKey_ProfileLevel: kVTProfileLevel_H264_Baseline_AutoLevel,
            kVTCompressionPropertyKey_ExpectedFrameRate: fps,
            // Windows requests a keyframe when it needs one; periodic keyframes are only a backup,
            // because each one is a burst many times a normal frame.
            kVTCompressionPropertyKey_MaxKeyFrameInterval: max(1,fps*2),
            kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration: 2.0,
            kVTCompressionPropertyKey_AverageBitRate: bitrate*1_000_000
        ]
        for (key,value) in properties {
            let code = VTSessionSetProperty(encoder, key: key, value: value as CFTypeRef)
            if code != noErr { status("Encoder property \(key) unsupported (\(code))") }
        }
        let ready = VTCompressionSessionPrepareToEncodeFrames(encoder)
        guard ready == noErr else { shutdown("Hardware encoder preparation failed: \(ready)") }
        // This C API returns a retained CF object through void*. Keep ownership explicit.
        var hardware: Unmanaged<CFTypeRef>?
        let hardwareResult = VTSessionCopyProperty(encoder, key: kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder, allocator: nil, valueOut: &hardware)
        let hardwareValue = hardware?.takeRetainedValue()
        // RequireHardwareAcceleratedVideoEncoder makes creation fail if hardware is unavailable.
        // This redundant property query is diagnostic; it must not abort a prepared session.
        if hardwareResult != noErr {
            status("Encoder hardware property unavailable (\(hardwareResult)); required-hardware session prepared")
        } else if let hardwareValue, CFGetTypeID(hardwareValue) == CFBooleanGetTypeID() {
            let active = CFBooleanGetValue(unsafeBitCast(hardwareValue, to: CFBoolean.self))
            status("Encoder hardware property reported \(active); required-hardware session prepared")
        } else {
            status("Encoder hardware property returned no Boolean; required-hardware session prepared")
        }
        status("VideoToolbox hardware H.264; realtime, no B frames; bounded encoder submissions")
    }
    func shutdown(_ message: String) -> Never {
        if Thread.isMainThread { releaseAll(); status(message,paused:true); exit(1) }
        DispatchQueue.main.sync { self.releaseAll();status(message,paused:true) }
        exit(1)
    }
    func openStream(filter: SCContentFilter, config: SCStreamConfiguration) async throws {
        let next = SCStream(filter: filter, configuration: config, delegate: self)
        try next.addStreamOutput(self, type: .screen, sampleHandlerQueue: DispatchQueue(label: "MAC-DOW.capture", qos: .userInteractive))
        if config.capturesAudio { try next.addStreamOutput(self, type: .audio, sampleHandlerQueue: DispatchQueue(label: "mac-lan.audio", qos: .userInteractive)) }
        adopt(next)
        try await next.startCapture()
    }
    func adopt(_ next: SCStream) { stateLock.lock(); stream = next; stateLock.unlock() }
    // Counts a stop of the running stream within the last minute; nil for one already replaced.
    func retire(_ stopped: SCStream) -> Int? {
        let time = now()
        stateLock.lock(); defer { stateLock.unlock() }
        guard stopped === stream else { return nil }
        stream = nil; restarts = restarts.filter { time - $0 < 60 } + [time]
        return restarts.count
    }
    // macOS ends every screen capture when it clears caches on a nearly full disk: error -3821,
    // "Stream was stopped by the system". The display, the encoder and the link to Windows are
    // all still good, so the capture is started again in place and Windows sees a short freeze
    // instead of a lost session. Any other stop, or a restart that fails, ends the helper as
    // before so that Windows reconnects.
    func stream(_ stream: SCStream, didStopWithError error: Error) {
        let stopped = error as NSError, message = "Capture stopped: \(error.localizedDescription)"
        guard stopped.domain == SCStreamErrorDomain, stopped.code == -3821 else { shutdown(message) }
        guard let count = retire(stream) else { return }
        // A clean-up stops the capture a few times in a row; far more than that is something else.
        guard count <= restartLimit, let captureFilter, let captureConfig else { shutdown(message) }
        Task { await self.restartCapture(filter: captureFilter, config: captureConfig, message: message) }
    }
    func restartCapture(filter captureFilter: SCContentFilter, config captureConfig: SCStreamConfiguration, message: String) async {
        for attempt in 0..<3 {
            if attempt > 0 { try? await Task.sleep(nanoseconds: 500_000_000) }
            do {
                try await openStream(filter: captureFilter, config: captureConfig)
                status(restartNote(freeGB: freeDiskGB()))
                return
            } catch {}
        }
        shutdown(message)
    }
    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        if type == .audio { sendAudio(sampleBuffer); return }
        guard type == .screen, sampleBuffer.isValid, let image = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        let time = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        stateLock.lock()
        lastImage = image
        // Encoder timestamps must rise; a frame older than a re-sent keyframe is dropped.
        guard view, inFlight < (mode == "h264" ? 2 : 1), CMTimeCompare(time, lastEncoded) > 0 else { stateLock.unlock(); return }
        let started = now(), token = beginEncode(started)
        let force = forceKeyframe; forceKeyframe = false
        if mode == "h264" { lastEncoded = time }
        stateLock.unlock()
        if mode == "h264" {
            encodeH264(image, time: time, force: force, token: token)
        } else {
            defer { abandonEncode(token) }
            autoreleasepool {
                let ciImage = CIImage(cvPixelBuffer: image)
                guard let cg = ci.createCGImage(ciImage, from: ciImage.extent) else { return }
                let data = NSMutableData()
                guard let dest = CGImageDestinationCreateWithData(data, UTType.jpeg.identifier as CFString, 1, nil) else { return }
                CGImageDestinationAddImage(dest,cg,[kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
                if CGImageDestinationFinalize(dest) { writePacket(kind:1,data:data as Data,started:started) }
            }
        }
    }
    // Both are called with or without stateLock as noted; a token names one frame in the encoder.
    func beginEncode(_ started: TimeInterval) -> Int { // stateLock held
        inFlight += 1
        encodeToken = encodeToken >= 1_000_000_000 ? 1 : encodeToken + 1
        encodeStarts[encodeToken] = started
        return encodeToken
    }
    func abandonEncode(_ token: Int) { // stateLock not held
        stateLock.lock(); encodeStarts.removeValue(forKey: token); inFlight = max(0, inFlight - 1); stateLock.unlock()
    }
    func encodeH264(_ image: CVImageBuffer, time: CMTime, force: Bool, token: Int) {
        guard let encoder else { abandonEncode(token); return }
        let options: CFDictionary? = force ? [kVTEncodeFrameOptionKey_ForceKeyFrame: kCFBooleanTrue!] as CFDictionary : nil
        let result = VTCompressionSessionEncodeFrame(encoder, imageBuffer: image, presentationTimeStamp: time, duration: .invalid, frameProperties: options, sourceFrameRefcon: UnsafeMutableRawPointer(bitPattern: token), infoFlagsOut: nil)
        if result != noErr { abandonEncode(token); status("Video encode failed: \(result)",paused:true) }
    }
    // Answer a keyframe request now by re-encoding the newest image; if a frame is already
    // being encoded, the next captured frame becomes the keyframe instead.
    func resendKeyframe() {
        stateLock.lock()
        guard mode == "h264", view, inFlight == 0, let image = lastImage else { forceKeyframe = true; stateLock.unlock(); return }
        let host = CMClockGetTime(CMClockGetHostTimeClock())
        let time = CMTimeCompare(host, lastEncoded) > 0 ? host : CMTimeAdd(lastEncoded, CMTime(value: 1, timescale: 600))
        let token = beginEncode(now()); forceKeyframe = false; lastEncoded = time
        stateLock.unlock()
        encodeH264(image, time: time, force: true, token: token)
    }
    func encoded(_ sample: CMSampleBuffer, started: TimeInterval) {
        guard let format = CMSampleBufferGetFormatDescription(sample), let block = CMSampleBufferGetDataBuffer(sample) else { return }
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[CFString:Any]]
        let key = !(attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool ?? false)
        var data = Data()
        if key {
            var count = 0
            for index in 0..<2 {
                var pointer: UnsafePointer<UInt8>?, size = 0, header: Int32 = 0
                let result = CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, parameterSetIndex:index, parameterSetPointerOut:&pointer, parameterSetSizeOut:&size, parameterSetCountOut:&count, nalUnitHeaderLengthOut:&header)
                if result == noErr, let pointer {
                    let parameter = Data(bytes:pointer,count:size)
                    if index == 0 && size >= 4 {
                        let codec = String(format:"avc1.%02X%02X%02X",pointer[1],pointer[2],pointer[3])
                        if announcedCodec != codec { announcedCodec = codec; jsonStatus(["type":"video","codec":codec,"width":width,"height":height,"fps":fps,"hardware":true,"presentation":"fit"]) }
                    }
                    data.append(contentsOf:[0,0,0,1]);data.append(parameter)
                }
            }
        }
        let size = CMBlockBufferGetDataLength(block)
        var avcc = Data(count:size)
        let copied = avcc.withUnsafeMutableBytes { raw in CMBlockBufferCopyDataBytes(block, atOffset:0, dataLength:size, destination:raw.baseAddress!) }
        guard copied == noErr else { return }
        var offset = 0
        while offset+4 <= avcc.count {
            let length = avcc[offset..<offset+4].reduce(0) { ($0 << 8) | Int($1) };offset += 4
            guard length>0,offset+length<=avcc.count else { return }
            data.append(contentsOf:[0,0,0,1]);data.append(avcc[offset..<offset+length]);offset += length
        }
        writePacket(kind:key ? 2 : 3,data:data,started:started)
    }
    func writePacket(kind:UInt8,data:Data,started:TimeInterval) {
        guard data.count+9 <= 4*1024*1024 else { shutdown("Encoded frame exceeds transport limit") }
        outputLock.lock();defer { outputLock.unlock() }
        sequence &+= 1
        var packet = Data([kind]);var seq = sequence.bigEndian
        var elapsed = UInt32(min(4_000_000_000,max(0,(now()-started)*1_000_000))).bigEndian
        withUnsafeBytes(of:&seq) { packet.append(contentsOf:$0) };withUnsafeBytes(of:&elapsed) { packet.append(contentsOf:$0) };packet.append(data)
        writeFramed(packet)
    }
    func writeFramed(_ packet:Data) {
        var length = UInt32(packet.count).bigEndian
        var framed = Data();withUnsafeBytes(of:&length) { framed.append(contentsOf:$0) };framed.append(packet)
        do { try FileHandle.standardOutput.write(contentsOf:framed) } catch { shutdown("Viewer transport pipe closed") }
    }
    // Audio packets are kind 4 with their own sequence, so video gap detection never sees them:
    // [4][sequence u32][age u32][16-bit little-endian stereo PCM at 48 kHz]. age is how old the
    // first sample is as the packet leaves, in microseconds, so Windows can report the sound delay.
    var audioSequence: UInt32 = 0
    var audio = false
    func sendAudio(_ sampleBuffer: CMSampleBuffer) {
        stateLock.lock(); let active = view; stateLock.unlock()
        guard active, sampleBuffer.isValid, let format = CMSampleBufferGetFormatDescription(sampleBuffer),
              let description = CMAudioFormatDescriptionGetStreamBasicDescription(format)?.pointee,
              description.mFormatID == kAudioFormatLinearPCM, description.mFormatFlags & kAudioFormatFlagIsFloat != 0,
              description.mBitsPerChannel == 32, description.mChannelsPerFrame > 0 else { return }
        let frames = CMSampleBufferGetNumSamples(sampleBuffer)
        guard frames > 0, frames <= 48_000 else { return }
        let channels = Int(description.mChannelsPerFrame)
        let planar = description.mFormatFlags & kAudioFormatFlagIsNonInterleaved != 0
        var pcm = [Int16](repeating:0,count:frames*2)
        do {
            try sampleBuffer.withAudioBufferList { list, _ in
                for channel in 0..<2 {
                    let source = min(channel,channels-1)
                    let buffer = planar ? (source < list.count ? list[source] : list[0]) : list[0]
                    guard let data = buffer.mData else { continue }
                    let samples = data.assumingMemoryBound(to:Float.self)
                    let available = Int(buffer.mDataByteSize) / MemoryLayout<Float>.size
                    for frame in 0..<frames {
                        let index = planar ? frame : frame*channels+source
                        guard index < available else { break }
                        pcm[frame*2+channel] = Int16(max(-1,min(1,samples[index]))*32767)
                    }
                }
            }
        } catch { return }
        let captured = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        outputLock.lock();defer { outputLock.unlock() }
        audioSequence &+= 1
        let held = captured.isValid ? CMTimeGetSeconds(CMTimeSubtract(CMClockGetTime(CMClockGetHostTimeClock()), captured)) : 0
        var packet = Data([4]);var seq = audioSequence.bigEndian;var age = UInt32(held.isFinite ? max(0,min(4_000_000_000,held*1_000_000)) : 0).bigEndian
        withUnsafeBytes(of:&seq) { packet.append(contentsOf:$0) };withUnsafeBytes(of:&age) { packet.append(contentsOf:$0) }
        pcm.withUnsafeBytes { packet.append(contentsOf:$0) }
        writeFramed(packet)
    }
    func readInput() {
        let inbox = InputMailbox(receive: { [weak self] message, received in self?.input(message,received:received) }, failure: { [weak self] reason in
            guard let self else { return }
            switch reason {
            case .closed:
                self.releaseAll();status("Windows disconnected; capture stopped");exit(0)
            case .overflow:
                // Input pressure pauses control, never capture: video keeps playing while
                // held keys are released and the user clicks the Mac view again. No paused
                // status is sent, because Windows treats that as a reason to blank its view.
                self.revokedGeneration=self.currentGeneration
                self.releaseAll()
                self.reportControl("input-overflow",permission:AXIsProcessTrusted())
                self.paused=true
            case .invalid:
                self.shutdown("Native input message invalid")
            }
        })
        mailbox = inbox
        DispatchQueue.global(qos:.userInteractive).async {
            while let line = readLine(strippingNewline:true) {
                let received = now()
                if line.utf8.count>4096 { inbox.fail(.invalid);return }
                guard let data=line.data(using:.utf8),let message=(try? JSONSerialization.jsonObject(with:data)) as? [String:Any] else { inbox.fail(.invalid);return }
                inbox.push(message,received:received)
            }
            inbox.fail(.closed)
        }
    }
    // Windows shows the Mac's real pointer shape (resize arrows, I-beam, hand) over the stream.
    func reportCursor() {
        guard let cursor = NSCursor.currentSystem else { return }
        let size = cursor.image.size
        guard size.width >= 1, size.height >= 1, size.width <= 64, size.height <= 64,
              let rep = NSBitmapImageRep(bitmapDataPlanes:nil,pixelsWide:Int(size.width*2),pixelsHigh:Int(size.height*2),bitsPerSample:8,samplesPerPixel:4,hasAlpha:true,isPlanar:false,colorSpaceName:.deviceRGB,bytesPerRow:0,bitsPerPixel:0) else { return }
        rep.size = size
        guard let pixels=rep.bitmapData else { return }
        let byteCount=rep.bytesPerRow*rep.pixelsHigh
        // Clear transparent pixels and row padding for deterministic comparisons.
        memset(pixels,0,byteCount)
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep:rep)
        cursor.image.draw(in:NSRect(origin:.zero,size:size))
        NSGraphicsContext.restoreGraphicsState()
        let raster=CursorRaster(pixels:Data(bytes:pixels,count:byteCount),width:rep.pixelsWide,height:rep.pixelsHigh,bytesPerRow:rep.bytesPerRow,size:size,hotSpot:cursor.hotSpot)
        guard let png=cursorEncoding.encodeIfChanged(raster,encode:{rep.representation(using:.png,properties:[:])}) else { return }
        jsonStatus(["type":"cursor","png":png.base64EncodedString(),"x":Double(cursor.hotSpot.x),"y":Double(cursor.hotSpot.y)])
    }
    @objc func tick() {
        if now()-lastAlive>0.5 {lastAlive=now();jsonStatus(["type":"captureAlive"])}
        reportCursor()
        if lease.active && !lease.valid(now:now()) { revokedGeneration=currentGeneration;releaseAll();reportControl("lease-expired",permission:AXIsProcessTrusted(),generation:currentGeneration) }
        if now()-watchdogGrace>15 {
            // Tolerate brief Wi-Fi/driver stalls without ending video; control is still
            // released after the 850 ms lease. Stop only after a long viewer outage,
            // even if the parent host was killed.
            shutdown("Viewer heartbeat expired")
        }
        if windowID != 0 {
            guard let info = CGWindowListCopyWindowInfo([.optionIncludingWindow],windowID) as? [[String:Any]], let selected=info.first,
                  (selected[kCGWindowIsOnscreen as String] as? Bool)==true,
                  let bounds=selected[kCGWindowBounds as String] as? [String:Any],
                  let rect=CGRect(dictionaryRepresentation:bounds as CFDictionary) else { shutdown("Selected window closed or minimized; no desktop fallback") }
            if abs(frame.width-rect.width)>2 || abs(frame.height-rect.height)>2 { shutdown("Selected Mac window resized; reconnect to renegotiate capture geometry") }
            frame=rect
        }
        if lease.active && !scopeAllowsInput() { revokedGeneration=currentGeneration;releaseAll();reportControl("scope-blocked",permission:AXIsProcessTrusted());paused=true }
    }
    func scopeAllowsInput() -> Bool {
        if windowID == 0 { return true }
        guard NSWorkspace.shared.frontmostApplication?.processIdentifier == owner else { return false }
        let app=AXUIElementCreateApplication(owner)
        var focused:CFTypeRef?
        guard AXUIElementCopyAttributeValue(app,kAXFocusedWindowAttribute as CFString,&focused) == .success,
              let focused else { return false }
        let focusedWindow=unsafeBitCast(focused,to:AXUIElement.self)
        var position:CFTypeRef?,size:CFTypeRef?
        guard AXUIElementCopyAttributeValue(focusedWindow,kAXPositionAttribute as CFString,&position) == .success,
              AXUIElementCopyAttributeValue(focusedWindow,kAXSizeAttribute as CFString,&size) == .success,
              let position,let size else { return false }
        var p=CGPoint.zero,s=CGSize.zero
        guard AXValueGetValue(unsafeBitCast(position,to:AXValue.self),.cgPoint,&p),
              AXValueGetValue(unsafeBitCast(size,to:AXValue.self),.cgSize,&s),
              abs(p.x-frame.minX)<3,abs(p.y-frame.minY)<3,abs(s.width-frame.width)<3,abs(s.height-frame.height)<3 else { return false }
        var element:CFTypeRef?,role:CFTypeRef?
        if AXUIElementCopyAttributeValue(app,kAXFocusedUIElementAttribute as CFString,&element) == .success,let element {
            AXUIElementCopyAttributeValue(unsafeBitCast(element,to:AXUIElement.self),kAXRoleAttribute as CFString,&role)
            if let text=role as? String,text.contains("Menu") || text.contains("Sheet") { return false }
        }
        guard let list=CGWindowListCopyWindowInfo([.optionOnScreenOnly,.excludeDesktopElements],kCGNullWindowID) as? [[String:Any]] else { return false }
        // Any owner popup/menu/child above the selected window is excluded from capture: refuse control.
        for window in list where (window[kCGWindowOwnerPID as String] as? Int)==Int(owner) {
            if (window[kCGWindowAlpha as String] as? Double ?? 1) <= 0 { continue }
            return (window[kCGWindowNumber as String] as? UInt32)==windowID
        }
        return false
    }
    func pointerAllowsInput(_ point:CGPoint)->Bool {
        if windowID==0{return true}
        guard frame.contains(point),let list=CGWindowListCopyWindowInfo([.optionOnScreenOnly,.excludeDesktopElements],kCGNullWindowID) as? [[String:Any]] else{return false}
        for window in list {
            guard (window[kCGWindowAlpha as String] as? Double ?? 1)>0,
                  let bounds=window[kCGWindowBounds as String] as? [String:Any],
                  let rect=CGRect(dictionaryRepresentation:bounds as CFDictionary),rect.contains(point) else{continue}
            return (window[kCGWindowNumber as String] as? UInt32)==windowID
        }
        return false
    }
    func revoke(_ message:String) { revokedGeneration=currentGeneration;releaseAll();if !paused{status(message,paused:true);paused=true} }
    // generation names the control session a release refers to. After a network stall the queued
    // messages of a session that already ended arrive late; Windows uses this to tell a report
    // about that old session from one about the session it has since started.
    func reportControl(_ code:String,permission:Bool,active:Bool=false,generation:UInt64?=nil) {
        let state="\(code):\(permission):\(active):\(generation ?? 0)"
        guard state != lastControlState else { return }
        lastControlState=state
        let message:String
        switch code {
        case "accessibility-missing": message="Allow mac-lan in System Settings > Privacy & Security > Accessibility, then click the Mac desktop again."
        case "scope-blocked": message="Control paused: return to the selected Mac window, then click its view again."
        case "ready": message="Mac control active."
        case "view-only": message="Click the Mac desktop to control it."
        default: message="Control released. Click the Mac desktop again to resume."
        }
        var report:[String:Any]=["type":"controlStatus","code":code,"controlPermission":permission,"active":active,"message":message]
        if let generation { report["generation"]=generation }
        jsonStatus(report)
    }
    func input(_ m:[String:Any],received:TimeInterval) {
        guard let type=m["type"] as? String else { return }
        if type == "keyframe" { resendKeyframe();return }
        if type == "release" { revokedGeneration=currentGeneration;releaseAll();reportControl("view-only",permission:AXIsProcessTrusted());return }
        if type == "lease" {
            watchdogGrace=received
            stateLock.lock();view=(m["view"] as? Bool)==true;stateLock.unlock()
            let requested=(m["active"] as? Bool)==true
            let generation=(m["generation"] as? UInt64) ?? 0
            let permission=AXIsProcessTrusted()
            if !requested { revokedGeneration=currentGeneration;releaseAll();reportControl("view-only",permission:permission);return }
            guard generation>0,generation != revokedGeneration else { releaseAll();reportControl("generation-revoked",permission:permission,generation:generation);return }
            guard received+0.85>now() else { releaseAll();reportControl("stale-input",permission:permission,generation:generation);return }
            if generation != currentGeneration {
                clicks.reset()
                currentGeneration=generation
                if windowID != 0 { NSRunningApplication(processIdentifier:owner)?.activate(options:[]) }
            }
            let allowed=permission && scopeAllowsInput()
            if !allowed {
                revokedGeneration=currentGeneration;releaseAll()
                reportControl(permission ? "scope-blocked" : "accessibility-missing",permission:permission);paused=true
            } else { lease.update(true,now:received);reportControl("ready",permission:permission,active:true);paused=false }
            return
        }
        let permission=AXIsProcessTrusted()
        let reason = !permission ? "accessibility-missing" : received+0.85<=now() ? "stale-input" : !lease.valid(now:now()) ? "lease-expired" : !scopeAllowsInput() ? "scope-blocked" : ""
        guard reason.isEmpty else { revokedGeneration=currentGeneration;releaseAll();reportControl(reason,permission:permission,generation:currentGeneration);return }
        switch type {
        case "key":
            guard let c=m["code"] as? Int,c>=0,c<=126 else { return };let code=CGKeyCode(c),down=(m["down"] as? Bool)==true
            if code == 57 {
                if down { capsLock.toggle(); let event=CGEvent(keyboardEventSource:nil,virtualKey:57,keyDown:true);event?.type = .flagsChanged;event?.flags=modifiers();event?.post(tap:.cghidEventTap) }
                return
            }
            if down { keys.insert(code) } else { keys.remove(code) }
            reportHeld()
            let event=CGEvent(keyboardEventSource:nil,virtualKey:code,keyDown:down);event?.flags=modifiers();event?.post(tap:.cghidEventTap)
        case "move":
            guard let x=m["x"] as? Double,let y=m["y"] as? Double,x>=0,x<1,y>=0,y<1 else { return }
            point=CGPoint(x:frame.minX+x*frame.width,y:frame.minY+y*frame.height)
            guard pointerAllowsInput(point) else{revoke("Control paused: pointer target is outside the captured window or is occluded");return}
            clicks.move(to:point)
            let type:CGEventType=buttons.contains(0) ? .leftMouseDragged : buttons.contains(2) ? .rightMouseDragged : buttons.contains(1) ? .otherMouseDragged : .mouseMoved
            let button:CGMouseButton=buttons.contains(2) ? .right : buttons.contains(1) ? .center : .left
            let event=CGEvent(mouseEventSource:nil,mouseType:type,mouseCursorPosition:point,mouseButton:button);event?.flags=modifiers()
            let heldButton=buttons.contains(0) ? 0 : buttons.contains(2) ? 2 : 1
            event?.setIntegerValueField(.mouseEventClickState,value:clicks.held[heldButton] ?? 0)
            event?.post(tap:.cghidEventTap)
        case "button":
            guard let b=m["button"] as? Int,b>=0,b<=2 else { return };let down=(m["down"] as? Bool)==true
            guard buttons.contains(b) != down else { return }
            if down && !pointerAllowsInput(point){revoke("Control paused: excluded window under pointer");return}
            if down { buttons.insert(b) } else { buttons.remove(b) }
            reportHeld();postButton(b,down:down,received:received)
        case "scroll":
            guard let d=m["delta"] as? Int,abs(d)<=2400 else { return }
            guard pointerAllowsInput(point) else{revoke("Control paused: excluded scroll target");return}
            mouseWheelEvent(delta:d,point:point,flags:modifiers())?.post(tap:.cghidEventTap)
        default:break
        }
    }
    func modifiers()->CGEventFlags {
        var flags=CGEventFlags()
        if keys.contains(55)||keys.contains(54){flags.insert(.maskCommand)}
        if keys.contains(56)||keys.contains(60){flags.insert(.maskShift)}
        if keys.contains(58)||keys.contains(61){flags.insert(.maskAlternate)}
        if keys.contains(59)||keys.contains(62){flags.insert(.maskControl)}
        if capsLock {flags.insert(.maskAlphaShift)}
        return flags
    }
    func postButton(_ b:Int,down:Bool,received:TimeInterval=now()) {
        let flags=modifiers()
        let configured=NSEvent.doubleClickInterval
        let interval=configured>0 ? configured : 0.5
        let count=down ? clicks.down(b,at:point,time:received,interval:interval,flags:flags.rawValue) : clicks.up(b)
        mouseButtonEvent(b,down:down,point:point,flags:flags,count:count)?.post(tap:.cghidEventTap)
    }
    func reportHeld() { jsonStatus(["type":"held","keys":keys.map{Int($0)},"buttons":Array(buttons),"x":point.x,"y":point.y]) }
    func releaseAll() {
        lease.release()
        let held=keys;keys.removeAll()
        for code in held { let e=CGEvent(keyboardEventSource:nil,virtualKey:code,keyDown:false);e?.flags=[];e?.post(tap:.cghidEventTap) }
        let heldButtons=buttons;buttons.removeAll()
        for b in heldButtons { postButton(b,down:false) }
        clicks.reset()
        if !held.isEmpty || !heldButtons.isEmpty { reportHeld() }
    }
}

// Clip library thumbnails: one JPEG frame about a third of the way into a video
// (at most 2 s in), or its first frame. Reads only the named file; never captures,
// posts input or asks for permissions.
final class ThumbnailBox: @unchecked Sendable { var image: CGImage? }
func writeVideoThumbnail(_ input: String, _ output: String, _ requestedWidth: Int) -> Int32 {
    let width = max(64, min(requestedWidth, 1920))
    let asset = AVURLAsset(url: URL(fileURLWithPath: input))
    let generator = AVAssetImageGenerator(asset: asset)
    generator.appliesPreferredTrackTransform = true
    generator.maximumSize = CGSize(width: width, height: width)
    let tolerance = CMTime(seconds: 0.5, preferredTimescale: 600)
    generator.requestedTimeToleranceBefore = tolerance
    generator.requestedTimeToleranceAfter = tolerance
    let box = ThumbnailBox()
    let done = DispatchSemaphore(value: 0)
    asset.loadValuesAsynchronously(forKeys: ["duration"]) {
        let seconds = asset.duration.seconds
        let at = seconds.isFinite && seconds > 0 ? min(seconds / 3, 2) : 1
        for time in [CMTime(seconds: at, preferredTimescale: 600), .zero] {
            if let frame = try? generator.copyCGImage(at: time, actualTime: nil) { box.image = frame; break }
        }
        done.signal()
    }
    if done.wait(timeout: .now() + 20) == .timedOut { return 3 }
    guard let image = box.image,
          let destination = CGImageDestinationCreateWithURL(URL(fileURLWithPath: output) as CFURL, UTType.jpeg.identifier as CFString, 1, nil) else { return 4 }
    CGImageDestinationAddImage(destination, image, [kCGImageDestinationLossyCompressionQuality: 0.82] as CFDictionary)
    return CGImageDestinationFinalize(destination) ? 0 : 5
}

signal(SIGPIPE,SIG_IGN)
if CommandLine.arguments.count == 5 && CommandLine.arguments[1] == "--thumbnail" {
    exit(writeVideoThumbnail(CommandLine.arguments[2], CommandLine.arguments[3], Int(CommandLine.arguments[4]) ?? 320))
}
atexit { restoreMacOutput() }
signal(SIGTERM) { _ in restoreMacOutput(); exit(0) }
let args=CommandLine.arguments
if args.contains("--release-safe") {
    // Parent supervisor provides only previously acknowledged held inputs; no capture/listener.
    guard AXIsProcessTrusted(),let line=readLine(),line.utf8.count<=4096,let data=line.data(using:.utf8),
          let held=(try? JSONSerialization.jsonObject(with:data)) as? [String:Any] else { exit(2) }
    for c in (held["keys"] as? [Int] ?? []) where c>=0 && c<=126 {
        let e=CGEvent(keyboardEventSource:nil,virtualKey:CGKeyCode(c),keyDown:false);e?.flags=[];e?.post(tap:.cghidEventTap)
    }
    let x=held["x"] as? Double ?? 0,y=held["y"] as? Double ?? 0
    for b in (held["buttons"] as? [Int] ?? []) where b>=0 && b<=2 {
        let type:CGEventType=b==0 ? .leftMouseUp:b==2 ? .rightMouseUp:.otherMouseUp
        let button:CGMouseButton=b==0 ? .left:b==2 ? .right:.center
        CGEvent(mouseEventSource:nil,mouseType:type,mouseCursorPosition:CGPoint(x:x,y:y),mouseButton:button)?.post(tap:.cghidEventTap)
    }
    exit(0)
}
if args.contains("--self-test") {
    precondition(parseFit("fit=1920x1048")! == (1920,1048) && parseFit("fit=3840x2160")! == (3840,2160) && parseFit("fit=1024x600")! == (1024,600))
    for bad in ["fit=", "fit=1920", "fit=1920x", "fit=x1080", "fit=1921x1080", "fit=1920x1081", "fit=1022x600", "fit=1024x598", "fit=3842x2160", "fit=3840x2162", "fit=-1920x1080", "fit=1920x1080x2", "fit=1920X1080", "audio", "1920x1080", "fit= 1920x1080"] {
        precondition(parseFit(bad) == nil, "unsafe fit argument accepted")
    }
    precondition(restartNote(freeGB:8.9).contains("(8 GB free)") && restartNote(freeGB:8.9).contains("free up space"))
    precondition(!restartNote(freeGB:nil).contains("disk") && !restartNote(freeGB:120).contains("disk"))
    var cursorCache=CursorEncodingCache(), encodes=0
    let raster=CursorRaster(pixels:Data([0,0,0,0]),width:1,height:1,bytesPerRow:4,size:CGSize(width:1,height:1),hotSpot:.zero)
    let encode:()->Data? = { encodes += 1; return Data([1,2,3]) }
    precondition(cursorCache.encodeIfChanged(raster,encode:encode) != nil && encodes==1)
    for _ in 0..<100 { precondition(cursorCache.encodeIfChanged(raster,encode:encode)==nil) }
    precondition(encodes==1)
    var changes:[CursorRaster]=[]
    var changed=raster;changed.pixels[0]=255;changes.append(changed)
    changed=raster;changed.hotSpot.x=1;changes.append(changed)
    changed=raster;changed.size.width=0.5;changes.append(changed)
    changed=raster;changed.width=2;changes.append(changed)
    changed=raster;changed.height=2;changes.append(changed)
    changed=raster;changed.bytesPerRow=8;changes.append(changed)
    for change in changes {
        precondition(cursorCache.encodeIfChanged(change,encode:encode) != nil)
        precondition(cursorCache.encodeIfChanged(raster,encode:encode) != nil)
    }
    changed=raster;changed.hotSpot.y=1
    precondition(cursorCache.encodeIfChanged(changed,encode:{nil})==nil)
    precondition(cursorCache.encodeIfChanged(changed,encode:{Data(repeating:0,count:40_000)})==nil)
    precondition(cursorCache.encodeIfChanged(changed,encode:{Data()})==nil)
    precondition(cursorCache.encodeIfChanged(changed,encode:encode) != nil)
    print("PASS unchanged cursor skips encoding; pixel, hotspot, geometry changes and failed-encode retries preserved")
    // Construct and inspect real CGEvents, but never post them or query permissions.
    var clicks=ClickSequence()
    let p=CGPoint(x:100,y:100)
    for (index,t) in [1.0,1.2,1.4].enumerated() {
        let count=clicks.down(0,at:p,time:t,interval:0.5,flags:0)
        precondition(count==Int64(index+1))
        let down=mouseButtonEvent(0,down:true,point:p,flags:[],count:count)!
        let up=mouseButtonEvent(0,down:false,point:p,flags:[],count:clicks.up(0))!
        precondition(down.type == .leftMouseDown && up.type == .leftMouseUp)
        precondition(down.getIntegerValueField(.mouseEventClickState)==count && up.getIntegerValueField(.mouseEventClickState)==count)
    }
    precondition(clicks.down(0,at:p,time:2,interval:0.5,flags:0)==1);_ = clicks.up(0)
    // Small hand jitter still combines; moving away and back breaks the sequence.
    precondition(clicks.down(0,at:CGPoint(x:103,y:102),time:2.2,interval:0.5,flags:0)==2)
    clicks.move(to:CGPoint(x:120,y:100));clicks.move(to:p)
    precondition(clicks.held[0]==2 && clicks.up(0)==2)
    precondition(clicks.down(0,at:p,time:2.3,interval:0.5,flags:0)==1);_ = clicks.up(0)
    for b in [2,1,0] {
        precondition(clicks.down(b,at:p,time:2.4,interval:0.5,flags:0)==1)
        let event=mouseButtonEvent(b,down:false,point:p,flags:[.maskShift,.maskCommand],count:clicks.up(b))!
        precondition(event.type == (b==0 ? .leftMouseUp : b==2 ? .rightMouseUp : .otherMouseUp))
        precondition(event.getIntegerValueField(.mouseEventButtonNumber)==(b==0 ? 0 : b==2 ? 1 : 2))
        precondition(event.flags.contains(.maskShift) && event.flags.contains(.maskCommand) && event.location==p)
    }
    precondition(clicks.down(0,at:p,time:2.5,interval:0.5,flags:CGEventFlags.maskShift.rawValue)==1);_ = clicks.up(0)
    clicks.reset()
    precondition(clicks.down(0,at:p,time:2.6,interval:0.5,flags:0)==1)
    // A chord cannot continue the preceding click sequence; each up retains its down.
    precondition(clicks.down(2,at:p,time:2.7,interval:0.5,flags:0)==1)
    precondition(clicks.up(0)==1 && clicks.up(2)==1)
    precondition(clicks.down(2,at:p,time:2.8,interval:0.5,flags:0)==1);_ = clicks.up(2)
    clicks.reset()
    precondition(clicks.held.isEmpty && clicks.button==nil)
    precondition(clicks.down(0,at:p,time:3,interval:0.1,flags:0)==1);_ = clicks.up(0)
    precondition(clicks.down(0,at:p,time:3.2,interval:0.1,flags:0)==1);_ = clicks.up(0)
    precondition(clicks.down(0,at:CGPoint(x:110,y:100),time:3.3,interval:0.5,flags:0)==1)
    print("PASS synthetic single/double/triple click counts, paired up, timing, movement/drag, buttons, modifiers and release reset; no events posted")
    // Construct events without posting them. Remote wheel input must be a
    // mouse wheel, not a continuous trackpad gesture (AE handles them differently).
    for delta in [-120, 120] {
        let wheel = mouseWheelEvent(delta:delta,point:CGPoint(x:40,y:50),flags:.maskAlternate)!
        precondition(wheel.getIntegerValueField(.scrollWheelEventIsContinuous) == 0)
        precondition(wheel.getIntegerValueField(.scrollWheelEventPointDeltaAxis1) == Int64(delta))
        precondition(wheel.location == CGPoint(x:40,y:50) && wheel.flags.contains(.maskAlternate))
    }
    precondition(desktopCaptureDimensions(width: 1920, sourceWidth: 2560, sourceHeight: 1600, pointPixelScale: 1) == (1920, 1200))
    precondition(desktopCaptureDimensions(width: 1920, sourceWidth: 1280, sourceHeight: 800, pointPixelScale: 2) == (1920, 1200))
    precondition(desktopCaptureDimensions(width: 1920, sourceWidth: 1280, sourceHeight: 800, pointPixelScale: 1) == (1280, 800))
    precondition(desktopCaptureDimensions(width: 1280, sourceWidth: 2560, sourceHeight: 1600, pointPixelScale: 1) == (1280, 800))
    precondition(desktopCaptureDimensions(width: 1920, sourceWidth: 1920, sourceHeight: 1080, pointPixelScale: 1) == (1920, 1080))
    precondition(desktopCaptureDimensions(width: 1920, sourceWidth: 1440, sourceHeight: 2880, pointPixelScale: 1) == (1080, 2160))
    precondition(desktopCaptureDimensions(width: 1920, sourceWidth: 1281, sourceHeight: 801, pointPixelScale: 1) == (1280, 800))
    precondition(validCaptureFPS(60) && !validCaptureFPS(30) && !validCaptureFPS(15) && !validCaptureFPS(61))
    var l=Lease();precondition(!l.valid(now:0));l.update(true,now:1);precondition(l.valid(now:1.5));precondition(!l.valid(now:2));l.release();precondition(!l.valid(now:1))
    var delivered=0,failed=false
    let mailbox=InputMailbox(receive:{_,_ in delivered += 1},failure:{_ in failed=true})
    for _ in 0..<32 {mailbox.push(["type":"key","code":55],received:1)}
    mailbox.push(["type":"release"],received:2);mailbox.drain();precondition(delivered==1 && !failed)
    let overflowing=InputMailbox(receive:{_,_ in preconditionFailure("overflow must not deliver input")},failure:{reason in precondition(reason == .overflow);failed=true})
    for _ in 0..<33 {overflowing.push(["type":"key"],received:1)};overflowing.drain();precondition(failed)
    var coalesced:[String]=[],lastMove=0.0
    let moving=InputMailbox(receive:{message,_ in
        let type=message["type"] as? String ?? ""
        coalesced.append(type)
        if type == "move" { lastMove=message["x"] as? Double ?? 0 }
    },failure:{_ in preconditionFailure("coalesced moves must not overflow")})
    for index in 0..<64 {moving.push(["type":"move","x":Double(index)/64.0],received:1)}
    moving.push(["type":"button","button":0,"down":true],received:2)
    moving.drain();precondition(coalesced == ["move","button"] && lastMove == 63.0/64.0)
    var ordered:[String]=[], timestamps:[TimeInterval]=[]
    let edges=InputMailbox(receive:{message,received in
        ordered.append("\(message["type"] as! String):\(message["value"] as! Int)");timestamps.append(received)
    },failure:{_ in preconditionFailure("coalesced edge fixture must remain bounded")})
    for i in 0..<64 {edges.push(["type":"move","value":i],received:Double(i))}
    edges.push(["type":"button","value":1],received:64)
    for i in 65..<129 {edges.push(["type":"move","value":i],received:Double(i))}
    edges.push(["type":"button","value":0],received:129)
    edges.drain()
    precondition(ordered == ["move:63","button:1","move:128","button:0"] && timestamps == [63,64,128,129])
    print("PASS coalescing preserves button edges, newest positions and original receipt times")
    var resumed=0
    let recovering=InputMailbox(receive:{_,_ in resumed += 1},failure:{reason in precondition(reason == .overflow)})
    for _ in 0..<33 {recovering.push(["type":"key"],received:1)}
    recovering.drain();precondition(resumed == 0)
    recovering.push(["type":"key"],received:2);recovering.drain();precondition(resumed == 1)
    var closed=false
    let closing=InputMailbox(receive:{_,_ in preconditionFailure("closed input must not deliver messages")},failure:{reason in precondition(reason == .closed);closed=true})
    closing.push(["type":"key"],received:1);closing.fail(.closed);closing.drain();precondition(closed)
    print("PASS native 60 fps bounds, lease expiration/release, bounded/urgent mailbox, pointer coalescing and recovery after input pressure; no permission checks, capture or input")
    exit(0)
}
if args.contains("--check") { exit(existingPermissions() ? 0 : 2) }
guard existingPermissions() else { die("Grant Screen Recording yourself in System Settings before starting; mac-lan does not request it") }
if args.contains("--list") {
    Task {
        do { let c=try await shareable();let rows:[[String:Any]]=c.windows.filter{$0.isOnScreen && $0.frame.width>40 && $0.frame.height>40 && !($0.title ?? "").isEmpty}.prefix(200).map { ["id":$0.windowID,"title":String(($0.title ?? "").prefix(160)),"app":String(($0.owningApplication?.applicationName ?? "Mac app").prefix(100))] };let data=try JSONSerialization.data(withJSONObject:rows);try FileHandle.standardOutput.write(contentsOf:data);exit(0) }
        catch { die("Window enumeration failed: \(error)") }
    }
    RunLoop.main.run()
} else if args.count>=8, args.count<=10, Set(args.dropFirst(8)).count==args.count-8, args.dropFirst(8).allSatisfy({ $0=="audio" || parseFit($0) != nil }), args[1]=="--stream",let id=UInt32(args[2]),let width=Int(args[3]),let fps=Int(args[4]),let quality=Int(args[5]),let bitrate=Int(args[7]),
          width>=640,width<=1920,validCaptureFPS(fps),quality>=35,quality<=85,bitrate>=2,bitrate<=20,["h264","jpeg"].contains(args[6]) {
    let engine=Engine()
    engine.audio = args.dropFirst(8).contains("audio")
    engine.fit = args.dropFirst(8).compactMap(parseFit).first
    Task { do { try await engine.start(id:id,maxWidth:width,fps:fps,quality:quality,codec:args[6],bitrate:bitrate) } catch { die("Capture setup failed: \(error)") } }
    RunLoop.main.run()
} else { die("Usage: MacDowCapture --check | --list | --self-test | --stream WINDOW WIDTH FPS QUALITY h264|jpeg MBPS [audio] [fit=WIDTHxHEIGHT]") }
