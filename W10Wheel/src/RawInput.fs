module RawInput

open System
open System.Diagnostics
open System.Runtime.InteropServices
open System.Windows.Forms
open System.Threading
open System.ComponentModel

open WinAPI.RawInput
open Dialog

let mutable private sendWheelRaw: int -> int -> unit = (fun x y -> ())

let setSendWheelRaw f =
    sendWheelRaw <- f

// Registration state (used by the registration functions below).
// procRawInput also reads scrollRequested: Windows.sendWheelRaw does
// not check the scroll state itself, so forwarding movement while
// only the always-on registration is active would turn ordinary
// mouse movement into wheel input.
let private registrationLock = obj()
let mutable private isRegistered = false
let mutable private scrollRequested = false
let mutable private alwaysRequested = false

let private procRawInput (lParam:nativeint) (messageTime:uint32): unit =
    let mutable pcbSize = 0u
    let cbSizeHeader = uint32 <| Marshal.SizeOf(typeof<WinAPI.RAWINPUTHEADER>)

    let getRawInputData data =
        WinAPI.GetRawInputData(lParam, RID_INPUT, data, &pcbSize, cbSizeHeader)

    let isMouseMoveRelative (ri:WinAPI.RAWINPUT) =
        (ri.header.dwType = RIM_TYPEMOUSE) && (ri.mouse.usFlags = MOUSE_MOVE_RELATIVE)

    if (getRawInputData IntPtr.Zero) = 0u then
        let buf = Marshal.AllocHGlobal(int pcbSize)
        try
            if (getRawInputData buf) = pcbSize then
                let ri = Marshal.PtrToStructure(buf, typeof<WinAPI.RAWINPUT>) :?> WinAPI.RAWINPUT
                // Phase 0/1: record which device this event came from.
                Device.recordRawInput messageTime ri
                if scrollRequested && isMouseMoveRelative ri then
                    let rm = ri.mouse
                    sendWheelRaw rm.lLastX rm.lLastY
        finally
            Marshal.FreeHGlobal(buf)

type MessageWindow() =
    inherit NativeWindow()
    do
        let cp = CreateParams()
        cp.Parent <- HWND_MESSAGE
        base.CreateHandle(cp)

    override self.WndProc(m:Message byref): unit =
        if m.Msg = WM_INPUT then
            // Guarded because this also runs re-entrantly from
            // DispatchMessage inside the mouse hook while the
            // exclusion check pumps WM_INPUT (Device.fs); an
            // exception must not escape through those native
            // frames. A dropped Raw Input event only makes the
            // exclusion check fall back to conventional behaviour.
            try
                procRawInput m.LParam (WinAPI.GetMessageTime())
            with e ->
                Debug.WriteLine("RawInput: " + e.Message)
        
        base.WndProc(&m)

let private messageWindow = new MessageWindow()

let private registerMouseRawInputDevice (dwFlags:uint32) (hwnd:nativeint) =
    let rid = [| WinAPI.RAWINPUTDEVICE(HID_USAGE_PAGE_GENERIC, HID_USAGE_GENERIC_MOUSE, dwFlags, hwnd) |]
    let ridSize = uint32 <| Marshal.SizeOf(typeof<WinAPI.RAWINPUTDEVICE>)
    WinAPI.RegisterRawInputDevices(rid, 1u, ridSize)

// Registration state. Two independent requesters share one Windows
// registration: scroll mode (register/unregister, as before) and the
// optional always-on registration used by the per-device groundwork
// (deviceAlwaysRawInput=true). Scroll.Exit must not cancel the
// always-on registration, and vice versa.
let private ensureRegisteredLocked (): bool =
    if isRegistered then
        true
    elif registerMouseRawInputDevice RIDEV_INPUTSINK messageWindow.Handle then
        isRegistered <- true
        true
    else
        false

let private ensureUnregisteredLocked (): bool =
    if not isRegistered || scrollRequested || alwaysRequested then
        true
    elif registerMouseRawInputDevice RIDEV_REMOVE IntPtr.Zero then
        isRegistered <- false
        true
    else
        false

let private reportRegisterError () =
    Dialog.errorMessage ("Failed register RawInput: " + (WinError.getLastErrorMessage())) "Error"

let private reportUnregisterError () =
    Dialog.errorMessage ("Failed unregister RawInput: " + (WinError.getLastErrorMessage())) "Error"

let private setScrollRegistration (requested: bool) =
    lock registrationLock (fun () ->
        scrollRequested <- requested
        if requested then
            if not (ensureRegisteredLocked()) then reportRegisterError()
        else
            if not (ensureUnregisteredLocked()) then reportUnregisterError())

// Called from Ctx.loadProperties. With no properties key present, Ctx
// does not call this at all, so the default behaviour is unchanged.
let setAlwaysRegistrationEnabled (enabled: bool) =
    lock registrationLock (fun () ->
        alwaysRequested <- enabled
        if enabled then
            if not (ensureRegisteredLocked()) then reportRegisterError()
        else
            if not (ensureUnregisteredLocked()) then reportUnregisterError())

let isAlwaysRegistrationEnabled () =
    lock registrationLock (fun () -> alwaysRequested)

let register () =
    setScrollRegistration true

let unregister () =
    setScrollRegistration false
