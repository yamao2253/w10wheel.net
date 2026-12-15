# W10Wheel.NET

[日本語版 README](README.ja.md)
W10Wheel.NET is the Mouse Wheel Simulator for Windows 10.  
[W10Wheel (Java Edition)](https://github.com/ykon/w10wheel) ported to .NET Framework.
## Supported
Windows and .NET Framework 4.6.1 or later.
<https://www.microsoft.com/en-us/download/details.aspx?id=49981>
### Windows 8.1
Requires software to enable scroll inactive windows, such as WizMouse.  
<http://antibody-software.com/web/software/software/wizmouse-makes-your-mouse-wheel-work-on-the-window-under-the-mouse/>
### Windows 10
Enable the option.  
<https://www.thurrott.com/windows/windows-10/2435/windows-10-tip-scroll-inactive-windows>
## Usage
Please refer to this link: https://github.com/ykon/w10wheel.net/wiki

## Per-device selection
This fork can enable or disable the scroll mode per pointing device,
so that e.g. a trackball uses right-button-hold scrolling while a
mouse keeps its normal right-drag. With no device excluded, the
behaviour is exactly the same as upstream.

### Devices menu
Right-click the tray icon and open the "Devices" submenu. It lists
the connected mouse devices (keyboards with a mouse HID collection
are listed too). A check mark means the device is enabled; click an
item to toggle it. Changes take effect immediately and are saved to
the properties file (`~/.W10Wheel.properties`). An excluded device
that is not currently connected is shown with "(not connected)" so
that stale exclusions can be removed from the menu.

### Properties
The menu writes the following key; it can also be edited by hand.

```
excludedDevices=046D:C539,047D:8018
```

`excludedDevices` is a comma-separated list of `VID:PID` pairs
(semicolons and spaces also work, `VID_046D&PID_C539` form is
accepted, case does not matter). While the right button of an
excluded device is held, all mouse events pass through untouched,
so the right-drag works as usual.

If a device name in the menu is hard to tell apart, give it an alias:

```
deviceAlias.046D:C539=Logitech mouse
```

The alias is shown in the menu instead of the product name. Save the
properties file as UTF-8 when using non-ASCII aliases. `#` starts a
comment and cannot be used in an alias.

Two more keys exist for development and are not needed in normal use:

- `deviceMeasurementLog=true` logs both the low-level hook events
  and the Raw Input events to `~/.W10Wheel.device.log`.
- `deviceAlwaysRawInput=true` keeps Raw Input registered at all
  times. This is enabled automatically while any device is excluded.

### Per-application exclusion
Scroll mode can also be disabled per application, for programs
that use right-drag themselves (for example Bambu Studio, which
orbits the view with it). Right-click the tray icon and open the
"Apps" submenu: it lists the currently excluded applications
(unchecked, like an excluded device; check one to enable it
again), and "Add current app" adds the application that was in
the foreground most recently. Changes take effect immediately
and are saved to the properties file.

The menu writes the following key; it can also be edited by hand.

```
excludedApps=BambuStudio.exe
```

`excludedApps` is a comma-separated list of process names
(semicolons also work). Names are compared case-insensitively on
the file name only, with or without the `.exe` suffix. While the
cursor is over a window of a listed application, right-button
presses pass through untouched, whatever device they came from.
The window under the cursor decides, not the foreground window.

### How it works and limitations
The low-level mouse hook cannot tell which device an event came
from, so the right-button press is matched against Raw Input
(`WM_INPUT`) events by message time, and the device is identified
from the matching event. If no matching Raw Input event arrives
within 10 ms, the press is treated as not excluded (upstream
behaviour).

- Exclusion is per `VID:PID`: two devices with the same VID and PID
  cannot be distinguished, and toggling one toggles both.
- Only the right-button trigger is checked. Other triggers (left
  button, left+right, ...) are not affected by the exclusion.
- Per-application exclusion matches the process name only, so
  two different programs with the same executable name cannot be
  distinguished.
- Pressing the right button of another device while an excluded
  device's right button is held also passes through.

## License
The MIT License
