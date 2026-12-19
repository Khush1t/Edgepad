// Edgepad — trackpad edge & corner gestures for macOS, via private MultitouchSupport.
// Left edge: brightness · right: volume · top: keyboard light · bottom: media.
// Double-tap a corner or edge to run an action or open an app.
import SwiftUI
import AudioToolbox
import ServiceManagement

// MARK: - Gestures (pure; tested by --check)

enum Zone: String {
    case none, left, right, top, bottom, topLeft, topRight, bottomLeft, bottomRight
    static let slots: [Zone] = [.topLeft, .top, .topRight, .left, .right, .bottomLeft, .bottomRight]
    var horizontal: Bool { self == .top || self == .bottom }
    var isEdge: Bool { [.left, .right, .top, .bottom].contains(self) }
    var title: String { rawValue.replacingOccurrences(of: "([A-Z])", with: " $1", options: .regularExpression).lowercased() }
    var alignment: Alignment {
        let map: [Zone: Alignment] = [.topLeft: .topLeading, .top: .top, .topRight: .topTrailing, .left: .leading, .right: .trailing,
                                      .bottomLeft: .bottomLeading, .bottom: .bottom, .bottomRight: .bottomTrailing]
        return map[self] ?? .center
    }
    static func at(_ x: Double, _ y: Double, edge w: Double) -> Zone {
        let col = x < w ? 0 : x > 1 - w ? 2 : 1, row = y > 1 - w ? 0 : y < w ? 2 : 1
        let grid: [[Zone]] = [[.topLeft, .top, .topRight], [.left, .none, .right], [.bottomLeft, .bottom, .bottomRight]]
        return grid[row][col]
    }
}

enum GestureEvent: Equatable { case slideBegan(Zone), slide(Zone, Double), slideEnded(Zone), doubleTap(Zone, x: Double) }

struct GestureEngine {
    var edgeWidth = 0.12
    private(set) var down = false
    private var ignored = false, sliding = false, zone = Zone.none, moved = 0.0
    private var start = (x: 0.0, y: 0.0, t: 0.0), last = (x: 0.0, y: 0.0)
    private var lastTap: (zone: Zone, t: Double)?

    /// One frame of touches (normalized, y up). `suppress` ignores a touch that starts now.
    mutating func feed(_ fingers: [(x: Double, y: Double)], at t: Double, suppress: Bool = false) -> [GestureEvent] {
        guard let f = fingers.first else { // lift
            defer { down = false }
            guard down, !ignored else { return [] }
            if sliding { return [.slideEnded(zone)] }
            guard zone != .none, t - start.t < 0.3, moved < 0.03 else { return [] }
            if let p = lastTap, p.zone == zone, t - p.t < 0.5 { lastTap = nil; return [.doubleTap(zone, x: start.x)] }
            lastTap = (zone, t)
            return []
        }
        if !down { // touch down
            down = true; sliding = false; ignored = fingers.count > 1 || suppress
            if suppress { lastTap = nil }
            start = (f.x, f.y, t); last = f; moved = 0; zone = Zone.at(f.x, f.y, edge: edgeWidth)
            return []
        }
        if ignored { return [] }
        if fingers.count > 1 { ignored = true; return sliding ? [.slideEnded(zone)] : [] }
        moved = max(moved, hypot(f.x - start.x, f.y - start.y))
        let h = zone.horizontal
        if sliding {
            let d = h ? f.x - last.x : f.y - last.y
            last = f
            return d == 0 ? [] : [.slide(zone, d)]
        }
        guard zone.isEdge else { return [] }
        let along = h ? f.x - start.x : f.y - start.y, across = h ? f.y - start.y : f.x - start.x
        if abs(along) > 0.03, abs(along) > 2 * abs(across) { sliding = true; last = f; return [.slideBegan(zone), .slide(zone, along)] }
        if abs(across) > 0.03 { ignored = true } // ordinary pointer move off the edge
        return []
    }
}

// MARK: - System controls

enum Sys {
    /// Symbol from a private framework, or (lib nil) from anything already loaded.
    static func sym<T>(_ name: String, in lib: String? = nil, as _: T.Type) -> T? {
        let h = lib == nil ? UnsafeMutableRawPointer(bitPattern: -2) : dlopen("/System/Library/PrivateFrameworks/\(lib!).framework/\(lib!)", RTLD_LAZY)
        return dlsym(h, name).map { unsafeBitCast($0, to: T.self) }
    }

    /// Get (or set) a property of the default output/input audio device.
    @discardableResult
    static func audio<T: BitwiseCopyable>(_ sel: AudioObjectPropertySelector, _ value: T, input: Bool = false, set: Bool = false) -> T? {
        var dev = AudioObjectID(0), v = value, size = UInt32(4)
        var a = AudioObjectPropertyAddress(mSelector: input ? kAudioHardwarePropertyDefaultInputDevice : kAudioHardwarePropertyDefaultOutputDevice,
                                           mScope: kAudioObjectPropertyScopeGlobal, mElement: kAudioObjectPropertyElementMain)
        AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &a, 0, nil, &size, &dev)
        a = .init(mSelector: sel, mScope: input ? kAudioDevicePropertyScopeInput : kAudioDevicePropertyScopeOutput, mElement: kAudioObjectPropertyElementMain)
        size = UInt32(MemoryLayout<T>.size)
        let err = set ? AudioObjectSetPropertyData(dev, &a, 0, nil, size, &v) : AudioObjectGetPropertyData(dev, &a, 0, nil, &size, &v)
        return err == noErr ? v : nil
    }
    static var volume: Double? { audio(kAudioHardwareServiceDeviceProperty_VirtualMainVolume, Float32(0)).map(Double.init) }
    static func setVolume(_ v: Double) {
        audio(kAudioHardwareServiceDeviceProperty_VirtualMainVolume, Float32(v), set: true)
        if v > 0 { audio(kAudioDevicePropertyMute, UInt32(0), set: true) }
    }
    static func toggleMute(input: Bool = false) -> Bool {
        let mute = audio(kAudioDevicePropertyMute, UInt32(0), input: input) == 0
        audio(kAudioDevicePropertyMute, UInt32(mute ? 1 : 0), input: input, set: true)
        return mute
    }

    static let display = { // built-in panel
        var ids = [CGDirectDisplayID](repeating: 0, count: 8), n: UInt32 = 0
        CGGetOnlineDisplayList(8, &ids, &n)
        return ids.prefix(Int(n)).first { CGDisplayIsBuiltin($0) != 0 } ?? CGMainDisplayID()
    }()
    static var brightness: Double? {
        var b: Float = 0
        let get = sym("DisplayServicesGetBrightness", in: "DisplayServices", as: (@convention(c) (UInt32, UnsafeMutablePointer<Float>) -> Int32).self)
        return get?(display, &b) == 0 ? Double(b) : nil
    }
    static func setBrightness(_ v: Double) {
        _ = sym("DisplayServicesSetBrightness", in: "DisplayServices", as: (@convention(c) (UInt32, Float) -> Int32).self)?(display, Float(v))
    }

    static let kb = dlopen("/System/Library/PrivateFrameworks/CoreBrightness.framework/CoreBrightness", RTLD_LAZY)
        .flatMap { _ in (NSClassFromString("KeyboardBrightnessClient") as? NSObject.Type)?.init() }
    static let kbID = (kb?.perform(NSSelectorFromString("copyKeyboardBacklightIDs"))?.takeRetainedValue() as? [NSNumber])?.first?.uint64Value ?? 1
    static var keyboardLight: Double? {
        let s = NSSelectorFromString("brightnessForKeyboard:")
        guard let kb else { return nil }
        return Double(unsafeBitCast(kb.method(for: s), to: (@convention(c) (NSObject, Selector, UInt64) -> Float).self)(kb, s, kbID))
    }
    static func setKeyboardLight(_ v: Double) {
        let s = NSSelectorFromString("setBrightness:forKeyboard:")
        guard let kb else { return }
        _ = unsafeBitCast(kb.method(for: s), to: (@convention(c) (NSObject, Selector, Float, UInt64) -> Bool).self)(kb, s, Float(v), kbID)
    }

    enum MediaKey: Int { case playPause = 16, next = 17, previous = 18 }
    static func mediaKey(_ k: MediaKey) { // needs Accessibility
        for state in [0xA, 0xB] {
            NSEvent.otherEvent(with: .systemDefined, location: .zero, modifierFlags: .init(rawValue: UInt(state << 8)), timestamp: 0,
                               windowNumber: 0, context: nil, subtype: 8, data1: k.rawValue << 16 | state << 8, data2: -1)?
                .cgEvent?.post(tap: .cghidEventTap)
        }
    }

    /// Playback position of whatever is playing. macOS only tells Apple-signed processes,
    /// so ask through /usr/bin/perl running the bundled nowplaying.dylib (~0.3 s).
    static func nowPlaying(_ done: @escaping (Double?) -> Void) {
        let p = Process(), out = Pipe()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/perl")
        p.arguments = ["-e", "require DynaLoader; DynaLoader::dl_install_xsub('main::go', DynaLoader::dl_find_symbol("
                       + "DynaLoader::dl_load_file($ARGV[0], 0), 'edgepad_elapsed')); go();",
                       Bundle.main.path(forResource: "nowplaying", ofType: "dylib") ?? ""]
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        p.terminationHandler = { _ in
            let v = Double(String(decoding: out.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines))
            DispatchQueue.main.async { done(v) }
        }
        if (try? p.run()) == nil { done(nil) }
    }
    static func seek(to t: Double) { sym("MRMediaRemoteSetElapsedTime", in: "MediaRemote", as: (@convention(c) (Double) -> Void).self)?(t) }

    static func dock(_ note: String) { sym("CoreDockSendNotification", as: (@convention(c) (CFString, UnsafeRawPointer?) -> Void).self)?(note as CFString, nil) }
    static func open(_ path: String) { NSWorkspace.shared.openApplication(at: URL(fileURLWithPath: path), configuration: .init()) }
    static var screenLocked: Bool { (CGSessionCopyCurrentDictionary() as? [String: Any])?["CGSSessionScreenIsLocked"] as? Bool ?? false }
    static func haptic() {
        if UserDefaults.standard.bool(forKey: "haptics") { NSHapticFeedbackManager.defaultPerformer.perform(.levelChange, performanceTime: .now) }
    }
}

// MARK: - Double-tap actions

enum SlotAction: String, CaseIterable {
    case none, mute, muteMic, playPause, nextTrack, previousTrack, missionControl, appWindows, showDesktop, spotlight,
         screenshot, lockScreen, sleepDisplay, openApp
    static let groups: [[SlotAction]] = [[.none], [.mute, .muteMic], [.playPause, .nextTrack, .previousTrack],
                                         [.missionControl, .appWindows, .showDesktop, .spotlight], [.screenshot, .lockScreen, .sleepDisplay]]
    var title: String {
        ["Nothing", "Mute Sound", "Mute Microphone", "Play or Pause", "Next Track", "Previous Track", "Mission Control", "App Windows",
         "Show Desktop", "Spotlight", "Screenshot", "Lock Screen", "Sleep Display", "Open App"][Self.allCases.firstIndex(of: self)!]
    }

    var symbol: String {
        ["plus", "speaker.slash.fill", "mic.slash.fill", "playpause.fill", "forward.fill", "backward.fill", "rectangle.3.group",
         "macwindow.on.rectangle", "menubar.dock.rectangle", "magnifyingglass", "camera.viewfinder", "lock.fill", "moon.fill", "app.dashed"][Self.allCases.firstIndex(of: self)!]
    }

    /// Runs the action; returns a status to show instead of the default symbol/title.
    func run(app: String?) -> (symbol: String, text: String)? {
        switch self {
        case .none: return nil
        case .mute: let m = Sys.toggleMute(); Sys.haptic(); return m ? ("speaker.slash.fill", "Muted") : ("speaker.wave.2.fill", "Sound on")
        case .muteMic: let m = Sys.toggleMute(input: true); Sys.haptic(); return m ? ("mic.slash.fill", "Mic off") : ("mic.fill", "Mic on")
        case .playPause: Sys.mediaKey(.playPause)
        case .nextTrack: Sys.mediaKey(.next)
        case .previousTrack: Sys.mediaKey(.previous)
        case .missionControl: Sys.dock("com.apple.expose.awake")
        case .appWindows: Sys.dock("com.apple.expose.front.awake")
        case .showDesktop: Sys.dock("com.apple.showdesktop.awake")
        case .spotlight: // ⌘Space, needs Accessibility
            for down in [true, false] {
                let e = CGEvent(keyboardEventSource: nil, virtualKey: 49, keyDown: down)
                e?.flags = .maskCommand
                e?.post(tap: .cghidEventTap)
            }
        case .screenshot: Sys.open("/System/Applications/Utilities/Screenshot.app")
        case .lockScreen: _ = Sys.sym("SACLockScreenImmediate", in: "login", as: (@convention(c) () -> Int32).self)?()
        case .sleepDisplay: _ = try? Process.run(URL(fileURLWithPath: "/usr/bin/pmset"), arguments: ["displaysleepnow"])
        case .openApp: if let app { Sys.open(app) }
        }
        Sys.haptic()
        return nil
    }
}

/// A zone's double-tap: "<zone>" = action, "<zone>.app" = app path.
struct Slot {
    let action: SlotAction, app: String?
    init(_ z: Zone) {
        action = SlotAction(rawValue: UserDefaults.standard.string(forKey: z.rawValue) ?? "") ?? .none
        app = UserDefaults.standard.string(forKey: z.rawValue + ".app").flatMap { $0.isEmpty ? nil : $0 }
    }
    var title: String { action == .openApp ? app.map { FileManager.default.displayName(atPath: $0).replacingOccurrences(of: ".app", with: "") } ?? "Open App" : action.title }
    static func set(_ z: Zone, _ a: SlotAction, app: String? = nil) {
        UserDefaults.standard.set(a.rawValue, forKey: z.rawValue)
        UserDefaults.standard.set(app, forKey: z.rawValue + ".app")
    }
}

// MARK: - Trackpad

let mtCallback: MTContactCallbackFunction = { _, touches, count, time, _ in
    let fingers = (0..<Int(count)).compactMap { i -> (x: Double, y: Double)? in
        guard let t = touches?[i], t.state == 4 || t.state == 5 else { return nil } // touching
        return (Double(t.normalized.position.x), Double(t.normalized.position.y))
    }
    Trackpad.shared.handle(fingers, time)
    return 0
}

final class Trackpad: ObservableObject {
    static let shared = Trackpad()
    @Published private(set) var devices = 0
    @Published private(set) var touches: [CGPoint] = [] // only while the panel is open
    @Published private(set) var live = false // panel open (its window is key)
    private var list: [AnyObject] = []
    private var refs: [MTDeviceRef] { list.map { Unmanaged.passUnretained($0).toOpaque() } }
    private var blocked: Set<String> = Sys.screenLocked ? ["lock"] : []
    private var engine = GestureEngine()
    private var level = 0.0, seekBase: Double?, seekOffset = 0.0, seekDone = false

    /// Listen only while enabled, awake and unlocked; stopped devices cost no battery.
    func refresh(restart: Bool = false) {
        let want = UserDefaults.standard.bool(forKey: "enabled") && blocked.isEmpty
        guard want != !list.isEmpty || (want && restart) else { return }
        for d in refs {
            Sys.sym("MTUnregisterContactFrameCallback", in: "MultitouchSupport", as: MTRegisterContactFrameCallbackFn.self)?(d, mtCallback)
            _ = Sys.sym("MTDeviceStop", in: "MultitouchSupport", as: MTDeviceStopFn.self)?(d)
        }
        list = want ? (Sys.sym("MTDeviceCreateList", in: "MultitouchSupport", as: MTDeviceCreateListFn.self)?()?.takeRetainedValue() as? [AnyObject] ?? []) : []
        for d in refs {
            Sys.sym("MTRegisterContactFrameCallback", in: "MultitouchSupport", as: MTRegisterContactFrameCallbackFn.self)?(d, mtCallback)
            _ = Sys.sym("MTDeviceStart", in: "MultitouchSupport", as: MTDeviceStartFn.self)?(d, 0)
        }
        devices = list.count
    }

    func observeSystem() {
        let ws = NSWorkspace.shared.notificationCenter, dc = DistributedNotificationCenter.default()
        let events: [(NotificationCenter, Notification.Name, String, Bool)] = [
            (ws, NSWorkspace.willSleepNotification, "sleep", true), (ws, NSWorkspace.screensDidSleepNotification, "screen", true),
            (ws, NSWorkspace.screensDidWakeNotification, "screen", false),
            (dc, .init("com.apple.screenIsLocked"), "lock", true), (dc, .init("com.apple.screenIsUnlocked"), "lock", false),
            (dc, .init("com.apple.screensaver.didstart"), "saver", true), (dc, .init("com.apple.screensaver.didstop"), "saver", false),
        ]
        for (center, name, reason, on) in events {
            center.addObserver(forName: name, object: nil, queue: .main) { _ in
                if on { self.blocked.insert(reason) } else { self.blocked.remove(reason) }
                self.refresh()
            }
        }
        ws.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { _ in // devices need a moment after wake
            DispatchQueue.main.asyncAfter(deadline: .now() + 2) { self.blocked.remove("sleep"); self.refresh(restart: true) }
        }
        for (name, on) in [(NSWindow.didBecomeKeyNotification, true), (NSWindow.didResignKeyNotification, false)] {
            NotificationCenter.default.addObserver(forName: name, object: nil, queue: .main) { _ in self.live = on; if !on { self.touches = [] } }
        }
        refresh()
    }

    /// Multitouch thread; only called while fingers are on the trackpad.
    func handle(_ fingers: [(x: Double, y: Double)], _ t: Double) {
        if live {
            let points = fingers.map { CGPoint(x: $0.x, y: 1 - $0.y) }
            DispatchQueue.main.async { if self.touches != points { self.touches = points } }
        }
        var typing = false
        if !engine.down {
            guard !fingers.isEmpty else { return }
            let d = UserDefaults.standard // read once per touch
            engine.edgeWidth = d.double(forKey: "edgeWidth")
            typing = d.bool(forKey: "typingGuard") && CGEventSource.secondsSinceLastEventType(.combinedSessionState, eventType: .keyDown) < 1
        }
        let events = engine.feed(fingers, at: t, suppress: typing)
        if !events.isEmpty { DispatchQueue.main.async { events.forEach(self.run) } }
    }

    private func run(_ e: GestureEvent) {
        let d = UserDefaults.standard
        switch e {
        case .slideBegan(.left): level = Sys.brightness ?? 0
        case .slideBegan(.right): level = Sys.volume ?? 0
        case .slideBegan(.top): level = Sys.keyboardLight ?? 0
        case .slideBegan(.bottom) where d.bool(forKey: "edgeBottom"):
            (seekBase, seekOffset, seekDone) = (nil, 0, false)
            Sys.nowPlaying { base in
                guard let base else { return HUD.shared.show(.bottom, "play.slash", text: "Nothing playing") }
                self.seekBase = base
                if self.seekDone { self.seek() }
            }
        case .slide(.bottom, let delta) where d.bool(forKey: "edgeBottom"):
            seekOffset += delta * 90 * d.double(forKey: "sensitivity")
            HUD.shared.show(.bottom, seekOffset < 0 ? "gobackward" : "goforward", text: String(format: "%+.0f sec", seekOffset))
        case .slide(let z, let delta) where z != .bottom && (z != .top || d.bool(forKey: "edgeTop")):
            let old = level
            level = min(1, max(0, level + delta * d.double(forKey: "sensitivity")))
            setLevel(z, level)
            if Int(old * 10) != Int(level * 10) || (old != level && (level == 0 || level == 1)) { Sys.haptic() }
        case .slideEnded(.bottom):
            seekDone = true
            seek()
        case .doubleTap(.bottom, let x) where d.bool(forKey: "edgeBottom"):
            let a: SlotAction = x < 1 / 3 ? .previousTrack : x < 2 / 3 ? .playPause : .nextTrack
            _ = a.run(app: nil)
            HUD.shared.show(.bottom, a.symbol, text: a.title)
        case .doubleTap(let z, _) where z != .bottom:
            let s = Slot(z)
            guard s.action != .none else { return }
            let status = s.action.run(app: s.app)
            HUD.shared.show(z, status?.symbol ?? s.action.symbol, text: status?.text ?? s.title)
        default: break
        }
    }

    /// Brightness (left), volume (right) or keyboard light (top), from a gesture or the panel's rails.
    func setLevel(_ z: Zone, _ v: Double) {
        let apply: [Zone: (Double) -> Void] = [.left: Sys.setBrightness, .right: Sys.setVolume, .top: Sys.setKeyboardLight]
        apply[z]?(v)
        HUD.shared.show(z, z == .left ? "sun.max.fill" : z == .top ? "light.max" : v == 0 ? "speaker.slash.fill" : "speaker.wave.3.fill", value: v)
    }

    private func seek() { // once the gesture ended and the position is known
        guard let base = seekBase, seekDone, seekOffset != 0 else { return }
        Sys.seek(to: max(0, base + seekOffset))
        seekBase = nil
    }
}

// MARK: - HUD

extension Zone {
    var levelName: String { self == .left ? "Brightness" : self == .right ? "Volume" : "Keyboard" }
}

/// The latest gesture result: shown as a glass pill, or live in the panel while it's open.
final class HUD: ObservableObject {
    static let shared = HUD()
    @Published private(set) var zone = Zone.none
    @Published private(set) var symbol = ""
    @Published private(set) var value: Double?
    @Published private(set) var text: String?
    @Published private(set) var tick = 0
    private var hide: DispatchWorkItem?

    private lazy var panel: NSPanel = {
        let p = NSPanel(contentRect: .init(x: 0, y: 0, width: 300, height: 60), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        p.isOpaque = false; p.backgroundColor = .clear; p.level = .screenSaver; p.hidesOnDeactivate = false; p.ignoresMouseEvents = true
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        let glass = NSGlassEffectView()
        glass.cornerRadius = 30
        glass.contentView = NSHostingView(rootView: HUDView(hud: self))
        p.contentView = glass
        return p
    }()

    func show(_ zone: Zone, _ symbol: String, value: Double? = nil, text: String? = nil) {
        (self.zone, self.symbol, self.value, self.text, tick) = (zone, symbol, value, text, tick + 1)
        guard !Trackpad.shared.live else { return } // the open panel shows it instead
        if !panel.isVisible, let f = (NSScreen.screens.first { $0.frame.contains(NSEvent.mouseLocation) } ?? NSScreen.main)?.frame {
            panel.setFrameOrigin(.init(x: f.midX - 150, y: f.minY + f.height * 0.12))
        }
        panel.alphaValue = 1
        panel.orderFrontRegardless()
        hide?.cancel()
        hide = DispatchWorkItem { [panel] in
            NSAnimationContext.runAnimationGroup({ $0.duration = 0.25; panel.animator().alphaValue = 0 }) {
                if panel.alphaValue == 0 { panel.orderOut(nil) } // off screen when idle
            }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.2, execute: hide!)
    }
}

struct HUDView: View {
    @ObservedObject var hud: HUD
    @Environment(\.colorScheme) private var scheme
    var body: some View {
        HStack(spacing: 18) {
            Image(systemName: hud.symbol, variableValue: hud.value).font(.system(size: 26, weight: .medium))
                .frame(width: 36).contentTransition(.symbolEffect(.replace))
            if let v = hud.value { // 16 steps, like the system HUD
                HStack(spacing: 3) {
                    ForEach(0..<16, id: \.self) { Capsule().fill(scheme.ink.opacity(Double($0) < (v * 16).rounded() ? 1 : 0.22)).frame(height: 5) }
                }
            }
            if let t = hud.text { Text(t).font(.system(size: 15, weight: .medium)); Spacer(minLength: 0) }
        }
        .padding(.horizontal, 24)
        .frame(width: 300, height: 60)
        .accessibilityElement(children: .combine)
    }
}

extension ColorScheme { var ink: Color { self == .dark ? .white : .black } } // solid, unlike vibrancy-dimmed .primary on glass

// MARK: - Logo: an "E" made of a trackpad's edges, open on the right, with a fingertip

struct LogoShape: Shape {
    var dot = false
    func path(in r: CGRect) -> Path {
        let s = min(r.width, r.height)
        func p(_ x: CGFloat, _ y: CGFloat) -> CGPoint { .init(x: r.midX + (x - 0.5) * s, y: r.midY + (y - 0.5) * s) }
        var path = Path()
        if dot { path.move(to: p(0.74, 0.5)); path.addLine(to: p(0.74, 0.5)); return path }
        path.move(to: p(0.78, 0.2))
        path.addArc(tangent1End: p(0.2, 0.2), tangent2End: p(0.2, 0.8), radius: 0.16 * s)
        path.addArc(tangent1End: p(0.2, 0.8), tangent2End: p(0.78, 0.8), radius: 0.16 * s)
        path.addLine(to: p(0.78, 0.8))
        path.move(to: p(0.2, 0.5))
        path.addLine(to: p(0.52, 0.5))
        return path
    }
}

func logo(_ size: CGFloat, _ line: Color = .primary, _ dot: Color = .accentColor, glow: Bool = false) -> some View {
    ZStack {
        LogoShape().stroke(line, style: .init(lineWidth: size * 0.1, lineCap: .round, lineJoin: .round))
        LogoShape(dot: true).stroke(dot, style: .init(lineWidth: size * 0.15, lineCap: .round))
            .shadow(color: dot.opacity(glow ? 0.9 : 0), radius: size * 0.06)
    }
    .frame(width: size, height: size)
}

// MARK: - Panel

struct Panel: View {
    @AppStorage("enabled") private var enabled = true
    @AppStorage("edgeTop") private var keyLight = true
    @AppStorage("edgeBottom") private var media = true
    @AppStorage("haptics") private var haptics = true
    @AppStorage("typingGuard") private var typingGuard = true
    @AppStorage("sensitivity") private var sensitivity = 2.0
    @AppStorage("edgeWidth") private var edgeWidth = 0.12
    @ObservedObject private var pad = Trackpad.shared
    @State private var showZones = false
    @State private var axTrusted = AXIsProcessTrusted()
    @State private var login = SMAppService.mainApp.status == .enabled

    var body: some View {
        VStack(spacing: 11) {
            HStack(spacing: 9) {
                logo(24, glow: true)
                VStack(alignment: .leading, spacing: 1) {
                    Text("Edgepad").font(.system(size: 14, weight: .semibold))
                    Text(!enabled ? "Paused" : pad.devices > 0 ? "Listening to your trackpad" : "No trackpad found")
                        .font(.system(size: 10.5)).foregroundStyle(.secondary)
                }
                Spacer()
                Toggle("Gestures", isOn: $enabled).toggleStyle(.switch).labelsHidden().onChange(of: enabled) { pad.refresh() }
            }

            LiveTrackpad(edgeWidth: edgeWidth, showZones: showZones)

            GlassEffectContainer(spacing: 12) {
                HStack(spacing: 0) {
                    toggle("light.max", "Key light", $keyLight)
                    toggle("playpause.fill", "Media", $media)
                    toggle("waveform", "Haptics", $haptics)
                    toggle("keyboard", "Typing guard", $typingGuard)
                }
            }

            VStack(spacing: 9) {
                setting("Sensitivity", "\(sensitivity.formatted())×") { Slider(value: $sensitivity, in: 0.5...4, step: 0.5) }
                setting("Edge size", "\(Int((edgeWidth * 100).rounded()))%") { Slider(value: $edgeWidth, in: 0.06...0.2) { showZones = $0 } }
            }
            .padding(12)
            .glassEffect(.regular, in: .rect(cornerRadius: 18))

            if !axTrusted {
                Button { NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility")!) } label: {
                    Label("Allow Accessibility for media keys", systemImage: "hand.raised.fill").frame(maxWidth: .infinity).padding(.vertical, 7)
                }
                .buttonStyle(.plain)
                .glassEffect(.regular.tint(.yellow.opacity(0.35)).interactive(), in: .capsule)
            }

            HStack {
                Toggle("Open at login", isOn: $login).toggleStyle(.switch).controlSize(.mini)
                    .onChange(of: login) { try? login ? SMAppService.mainApp.register() : SMAppService.mainApp.unregister() }
                Spacer()
                Button("Quit") { NSApp.terminate(nil) }.buttonStyle(.glass).keyboardShortcut("q")
            }
            .foregroundStyle(.secondary)
        }
        .font(.system(size: 11.5))
        .padding(13)
        .frame(width: 290)
        .task { while !Task.isCancelled { axTrusted = AXIsProcessTrusted(); try? await Task.sleep(for: .seconds(2)) } }
    }

    private func toggle(_ icon: String, _ label: String, _ on: Binding<Bool>) -> some View {
        VStack(spacing: 5) {
            Button { on.wrappedValue.toggle() } label: {
                Image(systemName: icon).font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(on.wrappedValue ? Color.white : Color.secondary)
                    .symbolEffect(.bounce, value: on.wrappedValue)
                    .frame(width: 38, height: 38)
                    .contentShape(.circle)
            }
            .buttonStyle(.plain)
            .glassEffect(on.wrappedValue ? .regular.tint(.accentColor).interactive() : .regular.interactive(), in: .circle)
            .accessibilityLabel(label)
            .accessibilityValue(on.wrappedValue ? "On" : "Off")
            Text(label).font(.system(size: 10)).foregroundStyle(.secondary).fixedSize().accessibilityHidden(true)
        }
        .frame(maxWidth: .infinity)
    }

    private func setting(_ title: String, _ value: String, @ViewBuilder _ slider: () -> some View) -> some View {
        VStack(spacing: 4) {
            HStack {
                Text(title).fontWeight(.medium)
                Spacer()
                Text(value).font(.system(size: 11.5, design: .rounded)).monospacedDigit().foregroundStyle(.secondary)
            }
            slider().controlSize(.small)
        }
    }
}

/// The centerpiece: a glass trackpad that mirrors your fingers live. Its edges are the
/// level rails (drag them too); its corners and edge midpoints hold the double-tap actions.
struct LiveTrackpad: View {
    let edgeWidth: Double, showZones: Bool
    @AppStorage("edgeTop") private var keyLight = true
    @AppStorage("edgeBottom") private var media = true
    @ObservedObject private var pad = Trackpad.shared
    @ObservedObject private var hud = HUD.shared
    @State private var levels: [Zone: Double] = [:]
    @State private var active: Zone? // just changed: glows and shows its readout
    @State private var changes = 0
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.colorScheme) private var scheme
    private let w: CGFloat = 264, h: CGFloat = 165

    var body: some View {
        ZStack {
            if showZones { // edge-size preview
                Path { $0.addRect(.init(x: 0, y: 0, width: w, height: h))
                       $0.addRect(.init(x: w * edgeWidth, y: h * edgeWidth, width: w * (1 - 2 * edgeWidth), height: h * (1 - 2 * edgeWidth))) }
                    .fill(Color.accentColor.opacity(0.2), style: .init(eoFill: true))
            }
            readout
            rail(.left, at: .init(x: 12, y: h / 2), length: h - 88)
            rail(.right, at: .init(x: w - 12, y: h / 2), length: h - 88)
            rail(.top, at: .init(x: w / 2, y: 12), length: w - 114).opacity(keyLight ? 1 : 0.3)
            HStack(spacing: 18) {
                ForEach([("backward.fill", .previous), ("playpause.fill", .playPause), ("forward.fill", .next)] as [(String, Sys.MediaKey)], id: \.0) { icon, key in
                    Button { Sys.mediaKey(key) } label: { Image(systemName: icon).frame(width: 26, height: 22).contentShape(.rect) }
                        .buttonStyle(.plain)
                        .accessibilityLabel(String(describing: key))
                }
            }
            .font(.system(size: 11, weight: .semibold))
            .foregroundStyle(.secondary)
            .symbolEffect(.bounce, value: hud.zone == .bottom ? hud.tick : 0)
            .opacity(media ? 1 : 0.3)
            .position(x: w / 2, y: h - 14)
            ForEach(Zone.slots, id: \.self) { badge($0) }.id(changes)
            ForEach(pad.touches.indices, id: \.self) { i in // your fingers
                Circle().fill(.white).frame(width: 18, height: 18)
                    .shadow(color: .white.opacity(0.9), radius: 10)
                    .position(x: pad.touches[i].x * w, y: pad.touches[i].y * h)
                    .allowsHitTesting(false)
            }
        }
        .frame(width: w, height: h)
        .clipShape(.rect(cornerRadius: 22))
        .glassEffect(.regular, in: .rect(cornerRadius: 22))
        .task(id: hud.tick) {
            if levels.isEmpty { levels = [.left: Sys.brightness ?? 0, .right: Sys.volume ?? 0, .top: Sys.keyboardLight ?? 0] }
            guard hud.tick > 0 else { return }
            if let v = hud.value { levels[hud.zone] = v }
            withAnimation(reduceMotion ? nil : .smooth(duration: 0.3)) { active = hud.zone }
            try? await Task.sleep(for: .seconds(1.4))
            guard !Task.isCancelled else { return }
            withAnimation(reduceMotion ? nil : .smooth(duration: 0.5)) { active = nil }
        }
        .onChange(of: pad.live) { if pad.live { levels = [:]; changes += 1 } } // fresh values each time it opens
    }

    @ViewBuilder private var readout: some View {
        if let z = active {
            VStack(spacing: 2) {
                Image(systemName: hud.symbol, variableValue: hud.value).font(.system(size: 14, weight: .semibold))
                    .symbolEffect(.bounce, value: hud.tick)
                if let v = hud.value {
                    Text("\(Int((v * 100).rounded()))%").font(.system(size: 32, weight: .semibold, design: .rounded))
                        .contentTransition(.numericText(value: v))
                    Text(z.levelName).foregroundStyle(.secondary)
                } else if let t = hud.text {
                    Text(t).font(.system(size: 14, weight: .semibold, design: .rounded)).padding(.top, 2)
                }
            }
            .offset(y: 8)
            .transition(.opacity.combined(with: .scale(scale: 0.9)))
        } else if pad.touches.isEmpty {
            VStack(spacing: 6) {
                Image(systemName: "hand.point.up.left.fill").font(.system(size: 16))
                Text("Touch your trackpad")
            }
            .foregroundStyle(.tertiary)
            .transition(.opacity)
        }
    }

    private func rail(_ z: Zone, at p: CGPoint, length: CGFloat) -> some View {
        let v = levels[z] ?? 0, across: CGFloat = active == z ? 9 : 6
        let size = { (along: CGFloat) in z.horizontal ? CGSize(width: along, height: across) : CGSize(width: across, height: along) }
        return Capsule().fill(.primary.opacity(0.12))
            .overlay(alignment: z.horizontal ? .leading : .bottom) {
                Capsule().fill(scheme.ink.opacity(0.9)).frame(width: size(max(across, length * v)).width, height: size(max(across, length * v)).height)
            }
            .frame(width: size(length).width, height: size(length).height)
            .shadow(color: scheme.ink.opacity(active == z ? 0.6 : 0), radius: 8)
            .padding(12)
            .contentShape(.rect)
            .gesture(DragGesture(minimumDistance: 0).onChanged { g in
                let f = z.horizontal ? (g.location.x - 12) / length : 1 - (g.location.y - 12) / length
                Trackpad.shared.setLevel(z, min(1, max(0, f)))
            })
            .position(p)
            .accessibilityRepresentation { Slider(value: Binding(get: { v }, set: { Trackpad.shared.setLevel(z, $0) })) { Text(z.levelName) } }
    }

    private func badge(_ z: Zone) -> some View {
        let s = Slot(z), corner = !z.isEdge, size: CGFloat = corner ? 28 : s.action == .none ? 20 : 23
        let p: CGPoint = switch z {
        case .topLeft: .init(x: 23, y: 23)
        case .topRight: .init(x: w - 23, y: 23)
        case .bottomLeft: .init(x: 23, y: h - 23)
        case .bottomRight: .init(x: w - 23, y: h - 23)
        case .left: .init(x: 40, y: h / 2)
        case .right: .init(x: w - 40, y: h / 2)
        default: .init(x: w / 2, y: 32)
        }
        return Button { menu(z, s) } label: {
            Group {
                if s.action == .openApp, let app = s.app {
                    Image(nsImage: NSWorkspace.shared.icon(forFile: app)).resizable().padding(4)
                } else {
                    Image(systemName: s.action.symbol).font(.system(size: corner ? 11 : 9, weight: .semibold))
                        .foregroundStyle(s.action == .none ? Color.secondary.opacity(0.6) : .primary)
                }
            }
            .frame(width: size, height: size)
            .symbolEffect(.bounce, value: hud.zone == z ? hud.tick : 0)
            .contentShape(.circle)
        }
        .buttonStyle(.plain)
        .glassEffect(.regular.interactive(), in: .circle)
        .opacity(s.action == .none ? 0.55 : 1)
        .help("Double-tap \(z.title): \(s.title)")
        .accessibilityLabel("Double-tap \(z.title): \(s.title)")
        .position(p)
    }

    private func menu(_ z: Zone, _ s: Slot) {
        let m = NSMenu()
        var targets: [MenuTarget] = []
        func add(_ title: String, symbol: String? = nil, checked: Bool = false, _ fn: @escaping () -> Void) {
            targets.append(MenuTarget { fn(); changes += 1 })
            let item = m.addItem(withTitle: title, action: #selector(MenuTarget.fire), keyEquivalent: "")
            item.target = targets.last
            item.state = checked ? .on : .off
            item.image = symbol.flatMap { NSImage(systemSymbolName: $0, accessibilityDescription: nil) }
        }
        for group in SlotAction.groups {
            group.forEach { a in add(a.title, symbol: a == .none ? nil : a.symbol, checked: s.action == a) { Slot.set(z, a) } }
            m.addItem(.separator())
        }
        if let app = s.app { add("Open \(s.title)", checked: s.action == .openApp) { Slot.set(z, .openApp, app: app) } }
        add("Open App…", symbol: "app.badge.checkmark") {
            let p = NSOpenPanel()
            p.allowedContentTypes = [.application]
            p.directoryURL = URL(fileURLWithPath: "/Applications")
            NSApp.activate(ignoringOtherApps: true)
            if p.runModal() == .OK, let url = p.url { Slot.set(z, .openApp, app: url.path) }
        }
        withExtendedLifetime(targets) { _ = m.popUp(positioning: nil, at: NSEvent.mouseLocation, in: nil) } // blocks until closed
    }
}

final class MenuTarget: NSObject {
    let fn: () -> Void
    init(_ fn: @escaping () -> Void) { self.fn = fn }
    @objc func fire() { fn() }
}

// MARK: - App

@MainActor let menuBarIcon = {
    let r = ImageRenderer(content: logo(18, .black, .black))
    r.scale = 2
    let img = r.nsImage ?? NSImage()
    img.isTemplate = true
    return img
}()

struct EdgepadApp: App {
    init() {
        Trackpad.shared.observeSystem()
        _ = AXIsProcessTrustedWithOptions(["AXTrustedCheckOptionPrompt": true] as CFDictionary)
    }
    var body: some Scene {
        MenuBarExtra { Panel() } label: { Image(nsImage: menuBarIcon) }.menuBarExtraStyle(.window)
    }
}

@main enum Main {
    static func main() {
        UserDefaults.standard.register(defaults: [
            "enabled": true, "edgeTop": true, "edgeBottom": true, "haptics": true, "typingGuard": true, "sensitivity": 2.0, "edgeWidth": 0.12,
            "topLeft": "screenshot", "topRight": "mute", "bottomLeft": "sleepDisplay", "bottomRight": "lockScreen",
        ])
        let args = CommandLine.arguments
        if args.contains("--check") { return selfCheck() }
        if args.count > 2, args[1] == "--icon" { return MainActor.assumeIsolated { writeIcon(to: args[2]) } }
        EdgepadApp.main()
    }
}

// MARK: - Build & test helpers

@MainActor func writeIcon(to path: String) {
    let shape = RoundedRectangle(cornerRadius: 185, style: .continuous)
    let icon = shape
        .fill(LinearGradient(colors: [Color(red: 0.17, green: 0.18, blue: 0.22), Color(red: 0.04, green: 0.04, blue: 0.06)], startPoint: .top, endPoint: .bottom))
        .overlay(shape.fill(LinearGradient(colors: [.white.opacity(0.16), .clear], startPoint: .top, endPoint: .center))) // glass sheen
        .overlay(shape.strokeBorder(LinearGradient(colors: [.white.opacity(0.4), .white.opacity(0.04)], startPoint: .top, endPoint: .bottom), lineWidth: 5))
        .frame(width: 824, height: 824)
        .overlay(logo(540, .white, Color(red: 1, green: 0.62, blue: 0.04), glow: true)) // icon keeps the brand orange
        .shadow(color: .black.opacity(0.35), radius: 14, y: 12)
        .frame(width: 1024, height: 1024)
    guard let cg = ImageRenderer(content: icon).cgImage else { return }
    try? NSBitmapImageRep(cgImage: cg).representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
}

func selfCheck() {
    func expect(_ ok: Bool, _ name: String) { print(ok ? "PASS" : "FAIL", name); if !ok { exit(1) } }
    func run(_ frames: [(Double, [(x: Double, y: Double)])], typing: Bool = false) -> [GestureEvent] {
        var e = GestureEngine()
        return frames.flatMap { e.feed($0.1, at: $0.0, suppress: typing) }
    }
    let tapTR: [(Double, [(x: Double, y: Double)])] = [(0, [(0.95, 0.95)]), (0.1, []), (0.3, [(0.95, 0.95)]), (0.4, [])]
    let slide = run([(0, [(0.05, 0.3)]), (0.05, [(0.05, 0.35)]), (0.1, [(0.05, 0.5)]), (0.2, [])])
    let total = slide.reduce(0.0) { if case .slide(_, let d) = $1 { $0 + d } else { $0 } }
    expect(slide.first == .slideBegan(.left) && slide.last == .slideEnded(.left) && abs(total - 0.2) < 1e-9, "left-edge slide up = +0.2")
    expect(run(tapTR) == [.doubleTap(.topRight, x: 0.95)], "double-tap top-right corner")
    expect(run(tapTR, typing: true).isEmpty, "double-tap while typing is ignored")
    expect(run([(0, [(0.03, 0.5)]), (0.1, []), (0.3, [(0.03, 0.5)]), (0.4, [])]) == [.doubleTap(.left, x: 0.03)], "double-tap left edge")
    expect(run([(0, [(0.95, 0.95)]), (0.1, []), (1.0, [(0.95, 0.95)]), (1.1, [])]).isEmpty, "slow double tap does nothing")
    expect(run([(0, [(0.05, 0.5)]), (0.05, [(0.2, 0.52)]), (0.1, [(0.3, 0.5)]), (0.2, [])]).isEmpty, "pointer move off the edge is ignored")
    expect(run([(0, [(0.05, 0.3), (0.3, 0.3)]), (0.1, [(0.05, 0.6), (0.3, 0.6)]), (0.2, [])]).isEmpty, "two-finger scroll is ignored")
    expect(run([(0, [(0.5, 0.5)]), (0.1, []), (0.2, [(0.5, 0.5)]), (0.3, [])]).isEmpty, "double tap in the middle is ignored")

    var position: Double?? = nil
    Sys.nowPlaying { position = $0 }
    while position == nil { RunLoop.main.run(until: Date() + 0.05) }
    Trackpad.shared.refresh()
    print("trackpads:", Trackpad.shared.devices, "| volume:", Sys.volume ?? -1, "| brightness:", Sys.brightness ?? -1,
          "| keyboard:", Sys.keyboardLight ?? -1, "| playing at:", position! ?? -1, "| accessibility:", AXIsProcessTrusted())
}
