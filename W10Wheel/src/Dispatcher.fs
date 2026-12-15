module Dispatcher

open System
open System.Diagnostics
open System.Threading
open System.Windows.Forms
open WinAPI.Message

type HookInfo = WinAPI.MSLLHOOKSTRUCT
type KHookInfo = WinAPI.KBDLLHOOKSTRUCT

let private procCommand (info: HookInfo): bool =
    if (info.mouseData >>> 16) <> 1u then
        false
    else
        Debug.WriteLine("receive (mouseData >>> 16) = 1")
        let msg = int (info.dwExtraInfo.ToUInt32())
        W10Message.procMessage msg

// Phase 0 measurement: log hook-side button events (Device decides
// whether the log is actually enabled). Movement is not logged here;
// Raw Input covers it, and logging every hook move would flood the
// file. Event names match the Raw Input side (Device.rawButtonNames)
// so the two logs can be compared by (time, event).
let private logHookEvent (msg: int) (info: HookInfo) =
    let name =
        match msg with
        | WM_LBUTTONDOWN -> Some "LeftDown"
        | WM_LBUTTONUP -> Some "LeftUp"
        | WM_RBUTTONDOWN -> Some "RightDown"
        | WM_RBUTTONUP -> Some "RightUp"
        | WM_MBUTTONDOWN -> Some "MiddleDown"
        | WM_MBUTTONUP -> Some "MiddleUp"
        | WM_XBUTTONDOWN ->
            Some (if Mouse.isXButton1 info.mouseData then "X1Down" else "X2Down")
        | WM_XBUTTONUP ->
            Some (if Mouse.isXButton1 info.mouseData then "X1Up" else "X2Up")
        | WM_MOUSEWHEEL -> Some "Wheel"
        | WM_MOUSEHWHEEL -> Some "HWheel"
        | _ -> None
    name |> Option.iter (fun n -> Device.recordHookEvent n info)

// Phase 2 per-device exclusion: while the right button of an
// excluded device is held, every mouse event passes through
// untouched, so EventHandler never sees the press and scroll mode
// cannot start. The matching RightUp clears the flag after passing
// through as well; passing only the Down would leave EventHandler
// with an unmatched Up.
let mutable private excludedRightButtonHeld = false

let private isInjected (info: HookInfo): bool =
    // LLMHF_INJECTED / LLMHF_LOWER_IL_INJECTED: synthetic events
    // (including ones W10Wheel itself sends) have no physical
    // device, so they are never excluded and never waited on.
    info.flags &&& 1u <> 0u || info.flags &&& 2u <> 0u

// Exclusion test for a right-button press. Runs inside the hook
// callback, so it must never throw: any failure means the press
// is treated as not excluded (conventional behaviour).
let private isExcludedPress (info: HookInfo): bool =
    try
        not (isInjected info)
        && ((Device.isAppExclusionEnabled()
             && Device.isExcludedAppAtPoint info.pt)
            || (Device.isExclusionEnabled()
                && Device.isExcludedRightDown info.time))
    with e ->
        Debug.WriteLine(
            "exclusion: check failed (" + e.Message
            + "); treating as not excluded")
        false

let private mouseProc nCode wParam info: nativeint =
    //Debug.WriteLine("mouseProc")
    let callNextHook = (fun _ -> WinHook.callNextMouseHook nCode wParam info)
    EventHandler.setCallNextHook callNextHook
    if nCode < 0 then
        callNextHook()
    else
        logHookEvent (wParam.ToInt32()) info
        if excludedRightButtonHeld then
            if wParam.ToInt32() = WM_RBUTTONUP then
                excludedRightButtonHeld <- false
            callNextHook()
        elif wParam.ToInt32() = WM_RBUTTONDOWN
             && isExcludedPress info then
            excludedRightButtonHeld <- true
            callNextHook()
        elif Ctx.isPassMode() then
            if wParam.ToInt32() = WM_MOUSEHWHEEL && procCommand info then
                IntPtr(1)
            else
                callNextHook()
        else
            match wParam.ToInt32() with
            | WM_MOUSEMOVE -> EventHandler.move info
            | WM_LBUTTONDOWN -> EventHandler.leftDown info
            | WM_LBUTTONUP -> EventHandler.leftUp info
            | WM_RBUTTONDOWN -> EventHandler.rightDown info
            | WM_RBUTTONUP -> EventHandler.rightUp info
            | WM_MBUTTONDOWN -> EventHandler.middleDown info
            | WM_MBUTTONUP -> EventHandler.middleUp info
            | WM_XBUTTONDOWN -> EventHandler.xDown info
            | WM_XBUTTONUP -> EventHandler.xUp info
            | WM_MOUSEWHEEL -> callNextHook()
            | WM_MOUSEHWHEEL ->
                if procCommand info then IntPtr(1) else callNextHook()
            | _ -> raise (InvalidOperationException())

let private getMouseDispatcher () = new WinAPI.LowLevelMouseProc(mouseProc)

let setMouseDispatcher () =
    WinHook.setMouseDispatcher (getMouseDispatcher ())

let private keyboardProc nCode wParam (info:KHookInfo): nativeint =
    let callNextHook = (fun _ -> WinHook.callNextKeyboardHook nCode wParam info)
    KEventHandler.setCallNextHook callNextHook
    if nCode < 0 || Ctx.isPassMode() then
        callNextHook()
    else
        match wParam.ToInt32() with
        | WM_KEYDOWN | WM_SYSKEYDOWN -> KEventHandler.keyDown info
        | WM_KEYUP | WM_SYSKEYUP -> KEventHandler.keyUp info
        | _ -> callNextHook()

let private getKeyboardDispatcher () = new WinAPI.LowLevelKeyboardProc(keyboardProc)

let setKeyboardDispatcher () =
    WinHook.setKeyboardDispatcher (getKeyboardDispatcher ())

