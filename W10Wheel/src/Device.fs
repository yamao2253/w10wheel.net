module Device

(*
 * Device identification and Phase 0 measurement support.
 *
 * The low-level mouse hook (WH_MOUSE_LL) cannot tell which physical
 * device an event came from: MSLLHOOKSTRUCT has no device field.
 * Raw Input can: RAWINPUTHEADER.hDevice plus GetRawInputDeviceInfo
 * yields a device name such as \\?\HID#VID_xxxx&PID_yyyy#...
 *
 * This module is the Phase 1 foundation for per-device selection:
 *  - resolve and cache hDevice -> device name (VID/PID included)
 *  - keep the most recent Raw Input button events in a ring buffer,
 *    so a later phase can match hook events to a device by the
 *    message time (MSLLHOOKSTRUCT.time vs GetMessageTime())
 *  - optionally (Phase 0) write both hook and Raw Input events to a
 *    log file, so the time-matching hypothesis can be measured on a
 *    real machine before Phase 2 relies on it
 *
 * Phase 2 adds per-device exclusion: right-button presses from
 * devices listed in the excludedDevices property pass through
 * without entering scroll mode (see the exclusion section below).
 *
 * The log file is written only while measurement is enabled from the
 * properties file (deviceMeasurementLog=true). Button events are kept
 * in the ring buffer regardless, because Phase 2 will need them;
 * movement events are recorded only in measurement mode.
 *)

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text
open System.Threading

open WinAPI.RawInput

[<Literal>]
let private RingCapacity = 128

type DeviceEvent =
    { Source: string            // "HOOK" or "RAW"
      Time: uint32              // MSLLHOOKSTRUCT.time / GetMessageTime()
      EventName: string         // LeftDown, RightUp, Wheel, Move, ...
      HDevice: nativeint        // IntPtr.Zero for hook events
      DeviceName: string option
      ButtonFlags: uint16       // RAWMOUSE.usButtonFlags (0 for hook)
      MouseData: uint32         // MSLLHOOKSTRUCT.mouseData (0 for raw)
      LastX: int
      LastY: int }

type private MeasurementState() =
    [<VolatileField>] static let mutable enabled = false

    static member Enabled
        with get () = enabled
        and set b = enabled <- b

let setMeasurementEnabled (b: bool) =
    MeasurementState.Enabled <- b

let isMeasurementEnabled () =
    MeasurementState.Enabled

let private logFilePath =
    Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".W10Wheel.device.log")

let getLogFilePath () = logFilePath

let private logLock = obj()
let mutable private logSeq = 0

let private writeLog (line: string) =
    if isMeasurementEnabled() then
        try
            lock logLock (fun () ->
                File.AppendAllText(logFilePath, line + Environment.NewLine))
        with e ->
            Debug.WriteLine("Device log failed: " + e.Message)

// ---------- device name resolution ----------

let private nameCache = Dictionary<nativeint, string>()
let private nameCacheLock = obj()

let resolveDeviceName (hDevice: nativeint): string option =
    if hDevice = IntPtr.Zero then
        None
    else
        lock nameCacheLock (fun () ->
            match nameCache.TryGetValue(hDevice) with
            | true, name -> Some name
            | _ ->
                let mutable size = 0u
                WinAPI.GetRawInputDeviceInfo(
                    hDevice, RIDI_DEVICENAME,
                    Unchecked.defaultof<StringBuilder>, &size) |> ignore
                if size = 0u then
                    None
                else
                    let sb = StringBuilder(int size)
                    let mutable size2 = size
                    let copied =
                        WinAPI.GetRawInputDeviceInfo(
                            hDevice, RIDI_DEVICENAME, sb, &size2)
                    if copied = UInt32.MaxValue then
                        None
                    else
                        let name = sb.ToString()
                        nameCache.[hDevice] <- name
                        Some name)

let private findToken (token: string) (name: string): string option =
    let i = name.IndexOf(token, StringComparison.OrdinalIgnoreCase)
    if i < 0 then
        None
    else
        let rest = name.Substring(i + token.Length)
        let endIdx = rest.IndexOfAny([| '#'; '&'; '\\' |])
        let v = if endIdx < 0 then rest else rest.Substring(0, endIdx)
        if v = "" then None else Some v

let vidPidOfName (name: string): string option * string option =
    (findToken "VID_" name, findToken "PID_" name)

let describeDevice (hDevice: nativeint): string =
    match resolveDeviceName hDevice with
    | Some name ->
        match vidPidOfName name with
        | Some v, Some p -> sprintf "%s [VID_%s PID_%s]" name v p
        | _ -> name
    | None -> sprintf "<unknown hDevice=0x%x>" (hDevice.ToInt64())

let enumerateDevices (): (nativeint * uint32 * string option) list =
    let cbSize = uint32 (Marshal.SizeOf(typeof<WinAPI.RAWINPUTDEVICELIST>))
    let mutable count = 0u
    let r0 = WinAPI.GetRawInputDeviceList(IntPtr.Zero, &count, cbSize)
    if r0 = UInt32.MaxValue || count = 0u then
        []
    else
        let buf = Marshal.AllocHGlobal(int count * int cbSize)
        try
            let mutable count2 = count
            let r = WinAPI.GetRawInputDeviceList(buf, &count2, cbSize)
            if r = UInt32.MaxValue then
                []
            else
                [ for i in 0 .. int count2 - 1 ->
                    let ptr =
                        IntPtr(buf.ToInt64() + int64 i * int64 cbSize)
                    let item =
                        Marshal.PtrToStructure(
                            ptr, typeof<WinAPI.RAWINPUTDEVICELIST>)
                        :?> WinAPI.RAWINPUTDEVICELIST
                    (item.hDevice, item.dwType,
                     resolveDeviceName item.hDevice) ]
        finally
            Marshal.FreeHGlobal(buf)

// ---------- recent event ring buffer ----------

let private ring = Queue<DeviceEvent>()
let private ringLock = obj()

let private addEvent (ev: DeviceEvent) =
    lock ringLock (fun () ->
        ring.Enqueue(ev)
        while ring.Count > RingCapacity do
            ring.Dequeue() |> ignore)

let recentEvents (): DeviceEvent list =
    lock ringLock (fun () -> List.ofSeq ring)

// Raw Input events observed at exactly this message time. Phase 2
// will use this to attach a device to a hook event; Phase 0 uses the
// log file below to check whether the times actually agree.
let findRawEventsByTime (time: uint32): DeviceEvent list =
    recentEvents ()
    |> List.filter (fun ev -> ev.Source = "RAW" && ev.Time = time)

// ---------- Phase 2: per-device exclusion ----------
//
// The excludedDevices property lists devices by VID:PID, separated
// by commas (semicolons and spaces also work), for example:
//   excludedDevices=046D:C539
//   excludedDevices=046D:C539,047D:8018
// Tokens such as "VID_046D&PID_C539" are accepted too: the first
// two 4-digit hex numbers in each token are taken as VID and PID.
//
// Matching a hook event to a device relies on the message time.
// Phase 0 measurement on a real machine (2026-12-16) showed that
// every hook RightDown/LeftDown had a Raw Input event with exactly
// the same time, carrying the device name, for both devices tested.
// Arrival order can swap, but only within about a millisecond, so
// the hook side waits briefly (see MatchWaitMilliseconds) for the
// Raw Input event to show up in the ring buffer / lastRawEvent.
// The hook and the Raw Input window share the main thread, so the
// wait pumps WM_INPUT messages (only those) instead of sleeping
// blindly; a plain sleep would block the message being waited for.
//
// If no Raw Input event with the same time arrives within the wait,
// the press is treated as NOT excluded (conventional behaviour).
// Guessing from the most recently seen device was rejected: the
// other device may have moved just before, and wrongly excluding
// the main device would break scroll mode, while wrongly including
// an excluded device only reproduces the old behaviour for one
// press. The wait only happens on right-button presses and only
// while exclusion is configured, and 10 ms is far below the
// low-level hook timeout, so the hook is never blocked for long.

[<Literal>]
let private MatchWaitMilliseconds = 10

let private excludedLock = obj()
let mutable private excludedVidPids: Set<string> = Set.empty

let private normalizeVidPid (vid: string) (pid: string): string =
    vid.ToUpperInvariant() + ":" + pid.ToUpperInvariant()

let private parseExcludedDevices (value: string): Set<string> =
    let hex4 =
        System.Text.RegularExpressions.Regex("[0-9A-Fa-f]{4}")
    value.Split([| ','; ';'; ' '; '\t' |],
                StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun token ->
        let ms = hex4.Matches(token)
        if ms.Count >= 2 then
            Some(normalizeVidPid ms.[0].Value ms.[1].Value)
        else
            Debug.WriteLine(
                "excludedDevices: ignoring token '" + token + "'")
            None)
    |> Set.ofArray

// Called from Ctx.loadProperties. Returns the number of devices
// configured, so the caller can enable always-on Raw Input
// registration when exclusion is in use.
let setExcludedDevices (value: string option): int =
    let parsed =
        match value with
        | Some v -> parseExcludedDevices v
        | None -> Set.empty
    lock excludedLock (fun () -> excludedVidPids <- parsed)
    parsed.Count

let isExclusionEnabled (): bool =
    lock excludedLock (fun () -> not excludedVidPids.IsEmpty)

let private isExcludedName (name: string option): bool =
    match name with
    | Some n ->
        match vidPidOfName n with
        | Some v, Some p ->
            lock excludedLock (fun () ->
                excludedVidPids.Contains(normalizeVidPid v p))
        | _ -> false
    | None -> false

// Most recent Raw Input mouse event of any kind (including Move),
// kept separately from the ring buffer so that matching still
// works when measurement logging is off. Updated by recordRawInput
// only while exclusion or measurement is enabled, or for button
// events, to avoid resolving device names on every movement in
// the default configuration.
let private lastRawLock = obj()
let mutable private lastRawEvent: DeviceEvent option = None

let private setLastRawEvent (ev: DeviceEvent) =
    lock lastRawLock (fun () -> lastRawEvent <- Some ev)

let private getLastRawEvent (): DeviceEvent option =
    lock lastRawLock (fun () -> lastRawEvent)

// Dispatch any queued WM_INPUT messages to the Raw Input window.
// Filtered to WM_INPUT only, so no other input is processed (and
// the hook is not re-entered) while matching.
let private pumpRawInputMessages () =
    let mutable msg = Unchecked.defaultof<WinAPI.MSG>
    while WinAPI.PeekMessage(&msg, IntPtr.Zero,
              uint32 WM_INPUT, uint32 WM_INPUT, 0x0001u) do // PM_REMOVE
        WinAPI.TranslateMessage(&msg) |> ignore
        WinAPI.DispatchMessage(&msg) |> ignore

// Find the device name for a hook event at the given message time,
// waiting briefly for the matching Raw Input event to arrive.
// A same-time event whose button flags contain the expected button
// is preferred; any same-time event with a device name is accepted
// as a fallback (the Phase 0 log showed the same-time Raw Input
// row carries the right device even when it is a Move row).
let private findDeviceNameAtTime
        (time: uint32) (expectedButtonFlag: uint16): string option =
    let deadline =
        DateTime.UtcNow.AddMilliseconds(float MatchWaitMilliseconds)
    let rec loop () =
        let lastRaw =
            match getLastRawEvent () with
            | Some ev when ev.Time = time -> [ ev ]
            | _ -> []
        let candidates =
            findRawEventsByTime time @ lastRaw
            |> List.filter (fun ev -> ev.DeviceName.IsSome)
        let preferred =
            candidates
            |> List.tryFind (fun ev ->
                ev.ButtonFlags &&& expectedButtonFlag <> 0us)
        match preferred, candidates with
        | Some ev, _ -> ev.DeviceName
        | None, ev :: _ -> ev.DeviceName
        | None, [] ->
            if DateTime.UtcNow < deadline then
                pumpRawInputMessages ()
                Thread.Sleep(1)
                loop ()
            else
                None
    loop ()

// True when a right-button press at the given hook message time
// came from an excluded device. Call only when isExclusionEnabled.
//
// This runs inside the low-level mouse hook callback, where an
// unhandled exception takes the whole process down, so every
// failure here (P/Invoke, message pumping, matching) is caught
// and treated as "not excluded", i.e. conventional behaviour.
let isExcludedRightDown (hookTime: uint32): bool =
    try
        match findDeviceNameAtTime hookTime RI_MOUSE_RIGHT_BUTTON_DOWN with
        | Some _ as name -> isExcludedName name
        | None ->
            Debug.WriteLine(
                "excludedDevices: no Raw Input event matched hook time "
                + string hookTime + "; treating as not excluded")
            false
    with e ->
        Debug.WriteLine(
            "excludedDevices: matching failed (" + e.Message
            + "); treating as not excluded")
        false

// ---------- recording ----------

let rawButtonNames (flags: uint16): string list =
    [ (RI_MOUSE_LEFT_BUTTON_DOWN, "LeftDown")
      (RI_MOUSE_LEFT_BUTTON_UP, "LeftUp")
      (RI_MOUSE_RIGHT_BUTTON_DOWN, "RightDown")
      (RI_MOUSE_RIGHT_BUTTON_UP, "RightUp")
      (RI_MOUSE_MIDDLE_BUTTON_DOWN, "MiddleDown")
      (RI_MOUSE_MIDDLE_BUTTON_UP, "MiddleUp")
      (RI_MOUSE_BUTTON_4_DOWN, "X1Down")
      (RI_MOUSE_BUTTON_4_UP, "X1Up")
      (RI_MOUSE_BUTTON_5_DOWN, "X2Down")
      (RI_MOUSE_BUTTON_5_UP, "X2Up")
      (RI_MOUSE_WHEEL, "Wheel")
      (RI_MOUSE_HWHEEL, "HWheel") ]
    |> List.filter (fun (bit, _) -> flags &&& bit <> 0us)
    |> List.map snd

let private formatEvent (ev: DeviceEvent) =
    let device =
        match ev.DeviceName with
        | Some name -> name.Replace("\"", "'")
        | None -> ""
    sprintf "seq=%d wall=%s source=%s time=%u event=%s hDevice=0x%x device=\"%s\" buttonFlags=0x%04x mouseData=0x%08x last=(%d,%d)"
        (Interlocked.Increment(&logSeq))
        (DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
        ev.Source ev.Time ev.EventName (ev.HDevice.ToInt64()) device
        ev.ButtonFlags ev.MouseData ev.LastX ev.LastY

let recordHookEvent (eventName: string) (info: WinAPI.MSLLHOOKSTRUCT) =
    if isMeasurementEnabled() then
        let ev =
            { Source = "HOOK"
              Time = info.time
              EventName = eventName
              HDevice = IntPtr.Zero
              DeviceName = None
              ButtonFlags = 0us
              MouseData = info.mouseData
              LastX = info.pt.x
              LastY = info.pt.y }
        addEvent ev
        writeLog (formatEvent ev)

let recordRawInput (messageTime: uint32) (ri: WinAPI.RAWINPUT) =
    if ri.header.dwType = RIM_TYPEMOUSE then
        let rm = ri.mouse
        let hasButtons = rm.usButtonFlags <> 0us
        // In the default configuration (no measurement, no
        // exclusion) movement events are not recorded at all, as
        // before. While exclusion is enabled, movement events are
        // kept as lastRawEvent (not in the ring buffer, which they
        // would flood) so time matching has a same-time row to
        // find even if the button row itself is delayed.
        if hasButtons || isMeasurementEnabled() || isExclusionEnabled() then
            let names = rawButtonNames rm.usButtonFlags
            let ev =
                { Source = "RAW"
                  Time = messageTime
                  EventName =
                    if names = [] then "Move"
                    else String.Join("+", names)
                  HDevice = ri.header.hDevice
                  DeviceName = resolveDeviceName ri.header.hDevice
                  ButtonFlags = rm.usButtonFlags
                  MouseData = 0u
                  LastX = rm.lLastX
                  LastY = rm.lLastY }
            setLastRawEvent ev
            if hasButtons || isMeasurementEnabled() then
                addEvent ev
            writeLog (formatEvent ev)
