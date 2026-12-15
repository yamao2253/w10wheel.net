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

// ---------- Phase 3: device menu support ----------
//
// The tray "Devices" submenu lists connected mouse devices and
// toggles their VID:PID in the excluded set. Exclusion stays
// VID:PID based (Phase 2), so several physical devices sharing a
// VID:PID appear as one menu entry with a count, and toggling it
// affects all of them, exactly as the properties file would.
//
// Display names are resolved in this priority order:
//   1. user alias from a deviceAlias.<VID:PID> property
//   2. USB product string via HidD_GetProductString
//   3. registry FriendlyName/DeviceDesc of the HID collection
//      node (instance id HID\VID_..&PID_..&MI_..&Col01\<instance>
//      derived from the Raw Input device name)
//   4. registry name of a USB parent node, found by walking up
//      the device tree with CfgMgr32 CM_Get_Parent
//   5. the VID:PID itself
// Generic class names ("HID-compliant mouse" and friends) count
// as "no name" at every step: the first version of this menu
// showed them for all four devices on the real machine, which
// distinguished nothing. DeviceDesc is often an indirect string
// "@input.inf,%HID.SvcDesc%;HID-compliant mouse"; only the part
// after the semicolon is considered. All name lookup is
// best-effort: any failure falls back to VID:PID and never
// throws into the menu code.

type MenuDevice =
    { VidPid: string        // normalized "VID:PID", upper case
      DisplayName: string   // product name if found, else VidPid
      Excluded: bool
      ConnectedCount: int } // 0 = in excludedDevices but not connected

let getExcludedVidPids (): Set<string> =
    lock excludedLock (fun () -> excludedVidPids)

// Toggle one VID:PID in the excluded set. Returns the new number
// of excluded devices, so the caller can enable always-on Raw
// Input registration while any exclusion is configured.
let setDeviceExcluded (vidPid: string) (excluded: bool): int =
    lock excludedLock (fun () ->
        excludedVidPids <-
            if excluded then
                excludedVidPids.Add(vidPid)
            else
                excludedVidPids.Remove(vidPid)
        excludedVidPids.Count)

// Current excluded set as an excludedDevices property value,
// sorted for a stable file. None when nothing is excluded, so
// the caller can remove the key instead of writing an empty one
// (an empty value would not parse back as a property line).
let excludedDevicesPropertyValue (): string option =
    let current = getExcludedVidPids ()
    if current.IsEmpty then
        None
    else
        Some(String.Join(",", current |> Set.toArray |> Array.sort))

// ---------- display names ----------

// Class-driver names that say nothing about which physical
// device this is. Compared case-insensitively; anything
// starting with "hid-compliant" or containing the Japanese
// equivalent is also treated as generic.
let private genericDeviceNames =
    Set.ofList
        [ "hid-compliant mouse"
          "hid-compliant device"
          "hid-compliant consumer control device"
          "hid-compliant system controller"
          "usb input device"
          "usb composite device"
          "usb device"
          "generic usb hub"
          "usb root hub"
          "mouse"
          // Japanese Windows localizations of the above
          "hid 準拠マウス"
          "hid 準拠デバイス"
          "usb 入力デバイス"
          "usb 複合デバイス"
          "汎用 usb ハブ"
          "usb ルート ハブ" ]

let private usableDeviceName (name: string option): string option =
    match name with
    | Some s ->
        let text = s.Trim()
        let lower = text.ToLowerInvariant()
        if text = ""
           || genericDeviceNames.Contains(lower)
           || lower.StartsWith("hid-compliant")
           || lower.Contains("準拠") then
            None
        else
            Some text
    | None -> None

// User aliases from deviceAlias.<VID:PID> properties, e.g.
// deviceAlias.046D:C539=Logitech mouse. An alias always wins
// over any name found from the device itself.
let private aliasLock = obj()
let mutable private deviceAliases: Map<string, string> = Map.empty

// Called from Ctx.loadProperties with the suffix/value pairs of
// the deviceAlias.* properties. The suffix is parsed leniently
// (first two 4-digit hex groups), like excludedDevices, so
// "046D:C539", "046d-c539" and "VID_046D&PID_C539" all work.
let setDeviceAliases (entries: (string * string) list): unit =
    try
        let hex4 =
            System.Text.RegularExpressions.Regex("[0-9A-Fa-f]{4}")
        let parsed =
            entries
            |> List.choose (fun (suffix, value) ->
                let alias = value.Trim()
                let ms = hex4.Matches(suffix)
                if alias <> "" && ms.Count >= 2 then
                    Some(normalizeVidPid ms.[0].Value ms.[1].Value,
                         alias)
                else
                    Debug.WriteLine(
                        "deviceAlias: ignoring '" + suffix + "'")
                    None)
            |> Map.ofList
        lock aliasLock (fun () -> deviceAliases <- parsed)
    with e ->
        Debug.WriteLine("setDeviceAliases failed: " + e.Message)

let private aliasOf (vidPid: string): string option =
    lock aliasLock (fun () -> deviceAliases.TryFind(vidPid))

let private parseDeviceDesc (desc: string): string option =
    // "@input.inf,%HID.SvcDesc%;HID-compliant mouse" -> the part
    // after the last semicolon. A plain description has none.
    let text =
        match desc.LastIndexOf(';') with
        | -1 -> desc.Trim()
        | i -> desc.Substring(i + 1).Trim()
    if text = "" || text.StartsWith("@") then None else Some text

let private instanceIdOfDeviceName (deviceName: string): string option =
    // \\?\HID#VID_..&PID_..&MI_..&Col01#<instance>#{guid}
    //   -> HID\VID_..&PID_..&MI_..&Col01\<instance>
    let trimmed =
        if deviceName.StartsWith(@"\\?\") then
            deviceName.Substring(4)
        else
            deviceName
    match trimmed.Split('#') with
    | [| enumerator; hardwareId; instance; _ |] ->
        Some(enumerator + "\\" + hardwareId + "\\" + instance)
    | _ -> None

// FriendlyName (vendor product name) or DeviceDesc from the
// registry Enum key of one device instance.
let private readEnumDeviceName (instanceId: string): string option =
    try
        use key =
            Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\" + instanceId)
        if isNull key then
            None
        else
            let value name =
                match key.GetValue(name) with
                | :? string as s -> parseDeviceDesc s
                | _ -> None
            match value "FriendlyName" with
            | Some _ as friendly -> friendly
            | None -> value "DeviceDesc"
    with e ->
        Debug.WriteLine("registry device name failed: " + e.Message)
        None

// Walk up the device tree (HID collection -> USB interface ->
// USB composite device) looking for a non-generic registry
// name. CfgMgr32 is used only to find parent instance ids; the
// names themselves still come from the registry, so the only
// P/Invoke surface is three plain signatures with no structs.
let private parentDeviceName (instanceId: string): string option =
    try
        let mutable devInst = 0u
        if WinAPI.CM_Locate_DevNode(&devInst, instanceId, 0u) <> 0u then
            None
        else
            let rec loop depth current =
                if depth <= 0 then
                    None
                else
                    let mutable parent = 0u
                    if WinAPI.CM_Get_Parent(&parent, current, 0u) <> 0u then
                        None
                    else
                        let buffer = StringBuilder(512)
                        let name =
                            if WinAPI.CM_Get_Device_ID(
                                   parent, buffer, buffer.Capacity, 0u) = 0u then
                                readEnumDeviceName (buffer.ToString())
                                |> usableDeviceName
                            else
                                None
                        match name with
                        | Some _ -> name
                        | None -> loop (depth - 1) parent
            loop 4 devInst
    with e ->
        Debug.WriteLine("parent device name failed: " + e.Message)
        None

// USB string descriptors via HidD. The HID collection is opened
// with zero access rights, which is enough for the string
// queries and does not disturb the system mouse stack. The
// product string is device-level (iProduct), so it names the
// physical product even for one collection of a composite
// device. The manufacturer string is prefixed when the product
// string does not already contain it (e.g. a Logitech receiver
// reporting just "USB Receiver").
let private hidProductName (deviceName: string): string option =
    try
        // FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING
        let handle =
            WinAPI.CreateFile(deviceName, 0u, 0x00000003u,
                              IntPtr.Zero, 3u, 0u, IntPtr.Zero)
        if handle = IntPtr.Zero || handle = IntPtr(-1) then
            None
        else
            try
                let readString query =
                    let buffer = StringBuilder(256)
                    // HidD buffer length is in bytes, not chars.
                    if query handle buffer
                           (uint32 (buffer.Capacity * 2)) then
                        let text = buffer.ToString().Trim()
                        if text = "" then None else Some text
                    else
                        None
                let product =
                    readString (fun h b n ->
                        WinAPI.HidD_GetProductString(h, b, n))
                    |> usableDeviceName
                let manufacturer =
                    readString (fun h b n ->
                        WinAPI.HidD_GetManufacturerString(h, b, n))
                    |> usableDeviceName
                match product, manufacturer with
                | Some p, Some m ->
                    if p.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0 then
                        Some p
                    else
                        Some(m + " " + p)
                | Some p, None -> Some p
                | None, _ -> None
            finally
                try
                    WinAPI.CloseHandle(handle) |> ignore
                with _ -> ()
    with e ->
        Debug.WriteLine("HidD product name failed: " + e.Message)
        None

let private friendlyNameCache = Dictionary<string, string option>()
let private friendlyNameCacheLock = obj()

let private resolveDeviceDisplayName (deviceName: string): string option =
    match hidProductName deviceName with
    | Some _ as found -> found
    | None ->
        match instanceIdOfDeviceName deviceName with
        | Some instanceId ->
            match readEnumDeviceName instanceId |> usableDeviceName with
            | Some _ as found -> found
            | None -> parentDeviceName instanceId
        | None -> None

// Cached per Raw Input device name. Aliases are not cached
// here; they are applied in listMenuDevices so that editing
// the properties file and reloading takes effect immediately.
let private friendlyNameOf (deviceName: string): string option =
    lock friendlyNameCacheLock (fun () ->
        match friendlyNameCache.TryGetValue(deviceName) with
        | true, cached -> cached
        | _ ->
            let found =
                try
                    resolveDeviceDisplayName deviceName
                with e ->
                    Debug.WriteLine(
                        "device display name failed: " + e.Message)
                    None
            friendlyNameCache.[deviceName] <- found
            found)

// Connected mouse devices grouped by VID:PID, plus any excluded
// VID:PID that is not currently connected (so a stale exclusion
// can still be removed from the menu). Sorted by display name,
// connected devices first. Never throws: on any failure the
// caller gets an empty list and shows a placeholder entry.
let listMenuDevices (): MenuDevice list =
    try
        let excluded = getExcludedVidPids ()
        let connected =
            enumerateDevices ()
            |> List.filter (fun (_, dwType, _) -> dwType = RIM_TYPEMOUSE)
            |> List.choose (fun (_, _, name) ->
                name
                |> Option.bind (fun n ->
                    match vidPidOfName n with
                    | Some v, Some p -> Some(normalizeVidPid v p, n)
                    | _ -> None))
            |> List.groupBy fst
            |> List.map (fun (vidPid, entries) ->
                let displayName =
                    match aliasOf vidPid with
                    | Some alias -> alias
                    | None ->
                        entries
                        |> List.tryPick (fun (_, n) -> friendlyNameOf n)
                        |> Option.defaultValue vidPid
                { VidPid = vidPid
                  DisplayName = displayName
                  Excluded = excluded.Contains(vidPid)
                  ConnectedCount = entries.Length })
        let connectedIds =
            connected |> List.map (fun d -> d.VidPid) |> Set.ofList
        let notConnected =
            excluded
            |> Set.filter (fun vidPid ->
                not (connectedIds.Contains(vidPid)))
            |> Set.toList
            |> List.map (fun vidPid ->
                { VidPid = vidPid
                  DisplayName =
                    aliasOf vidPid |> Option.defaultValue vidPid
                  Excluded = true
                  ConnectedCount = 0 })
        (connected |> List.sortBy (fun d -> d.DisplayName))
        @ (notConnected |> List.sortBy (fun d -> d.VidPid))
    with e ->
        Debug.WriteLine("listMenuDevices failed: " + e.Message)
        []

// ---------- Phase 4: per-application exclusion ----------
//
// The excludedApps property lists process names, separated by
// commas (semicolons also work), for example:
//   excludedApps=BambuStudio.exe
// While the cursor is over a window of a listed application,
// right-button presses pass through without entering scroll
// mode, whatever device they came from. This is for applications
// that use right-drag themselves (e.g. Bambu Studio orbits the
// view with it), where W10Wheel's right-drag scrolling conflicts.
//
// The window under the cursor is used, not the foreground
// window: the right-drag acts on the window under the cursor,
// which is not necessarily the active one (clicking an inactive
// window's client area, multi-monitor setups). The top-level
// ancestor (GA_ROOT) is resolved so child controls do not hide
// the owning application, and the process name comes from
// QueryFullProcessImageName on a limited-information handle, so
// no elevation is needed for same-user applications.
//
// Names are compared case-insensitively on the file name only,
// with or without the ".exe" suffix, so "BambuStudio",
// "bambustudio.exe" and a full path all match. The name as
// written is kept for display in the tray menu.
//
// Everything here runs inside the low-level mouse hook callback
// or the tray menu, so failures are caught and treated as
// "not excluded" (conventional behaviour); the process must
// never go down because an application could not be identified.

let private excludedAppsLock = obj()
// normalized name -> name as written (for menu display)
let mutable private excludedApps: Map<string, string> = Map.empty

let private normalizeAppName (name: string): string =
    let trimmed = name.Trim().Trim('"')
    let baseName =
        trimmed.Split([| '\\'; '/' |])
        |> Array.last
    let lowered = baseName.ToLowerInvariant()
    if lowered.EndsWith(".exe") then
        lowered.Substring(0, lowered.Length - 4)
    else
        lowered

let private parseExcludedApps (value: string): Map<string, string> =
    value.Split([| ','; ';' |],
                StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun token ->
        let name = token.Trim()
        if name = "" then
            None
        else
            Some(normalizeAppName name, name))
    |> Map.ofArray

// Called from Ctx.loadProperties. Returns the number of
// applications configured.
let setExcludedApps (value: string option): int =
    let parsed =
        match value with
        | Some v -> parseExcludedApps v
        | None -> Map.empty
    lock excludedAppsLock (fun () -> excludedApps <- parsed)
    parsed.Count

let isAppExclusionEnabled (): bool =
    lock excludedAppsLock (fun () -> not excludedApps.IsEmpty)

// Excluded application names as written, sorted for the menu.
let getExcludedApps (): string list =
    lock excludedAppsLock (fun () ->
        excludedApps
        |> Map.toList
        |> List.map snd
        |> List.sortBy (fun name -> name.ToLowerInvariant()))

// Add or remove one application. Returns the new number of
// excluded applications.
let setAppExcluded (name: string) (excluded: bool): int =
    lock excludedAppsLock (fun () ->
        let key = normalizeAppName name
        excludedApps <-
            if excluded then
                excludedApps.Add(key, name)
            else
                excludedApps.Remove(key)
        excludedApps.Count)

// Current excluded set as an excludedApps property value,
// sorted for a stable file. None when nothing is excluded, so
// the caller can remove the key instead of writing an empty one.
let excludedAppsPropertyValue (): string option =
    match getExcludedApps () with
    | [] -> None
    | names -> Some(String.Join(",", names))

// Process file name (e.g. "BambuStudio.exe") owning a window,
// or None when it cannot be determined.
let processNameOfWindow (hWnd: nativeint): string option =
    try
        if hWnd = IntPtr.Zero then
            None
        else
            let mutable pid = 0u
            WinAPI.GetWindowThreadProcessId(hWnd, &pid) |> ignore
            if pid = 0u then
                None
            else
                // PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
                let handle = WinAPI.OpenProcess(0x1000u, false, pid)
                if handle = IntPtr.Zero then
                    None
                else
                    try
                        let buffer = StringBuilder(1024)
                        let mutable size = buffer.Capacity
                        if WinAPI.QueryFullProcessImageName(
                               handle, 0, buffer, &size) then
                            let path = buffer.ToString()
                            Some(path.Split([| '\\'; '/' |])
                                 |> Array.last)
                        else
                            None
                    finally
                        WinAPI.CloseHandle(handle) |> ignore
    with e ->
        Debug.WriteLine(
            "excludedApps: process lookup failed: " + e.Message)
        None

// Process file name of the application under the cursor.
let processNameUnderCursor (point: WinAPI.POINT): string option =
    try
        let hWnd = WinAPI.WindowFromPoint(point)
        // GA_ROOT = 2: top-level window of the hierarchy.
        let root =
            if hWnd = IntPtr.Zero then
                IntPtr.Zero
            else
                WinAPI.GetAncestor(hWnd, 2u)
        processNameOfWindow(
            if root <> IntPtr.Zero then root else hWnd)
    with e ->
        Debug.WriteLine(
            "excludedApps: window lookup failed: " + e.Message)
        None

// Process file name of the foreground application.
let foregroundProcessName (): string option =
    try
        processNameOfWindow(WinAPI.GetForegroundWindow())
    with e ->
        Debug.WriteLine(
            "excludedApps: foreground lookup failed: " + e.Message)
        None

// True when a right-button press at the given cursor position
// is over a window of an excluded application. Call only when
// isAppExclusionEnabled. Never throws (hook callback).
let isExcludedAppAtPoint (point: WinAPI.POINT): bool =
    try
        match processNameUnderCursor point with
        | Some name ->
            lock excludedAppsLock (fun () ->
                excludedApps.ContainsKey(normalizeAppName name))
        | None -> false
    with e ->
        Debug.WriteLine(
            "excludedApps: check failed (" + e.Message
            + "); treating as not excluded")
        false

// Most recent foreground application worth offering in the
// tray menu ("add current app"). Opening the tray menu moves
// the foreground to the shell, so Ctx samples the foreground
// application on a timer and records it here; the shell
// (explorer.exe) and W10Wheel itself are not recorded, so the
// last real application the user was in stays available.
let private lastForegroundLock = obj()
let mutable private lastForegroundApp: string option = None

let noteForegroundApp (name: string option): unit =
    match name with
    | Some n ->
        let key = normalizeAppName n
        if key <> "explorer"
           && key <> normalizeAppName
                  (Process.GetCurrentProcess().ProcessName) then
            lock lastForegroundLock (fun () ->
                lastForegroundApp <- Some n)
    | None -> ()

let getLastForegroundApp (): string option =
    lock lastForegroundLock (fun () -> lastForegroundApp)
