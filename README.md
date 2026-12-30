# InUsb1

A tiny .NET 11 library for Windows that finds an IN-USB-1 (VEC USB Footpedal) and reads its three switches. It handles finding the pedal, listening for button reports, decoding them, and reconnecting after an unplug. It does not send keys or draw anything.

This hardware reports each pedal as on/off (0% or 100%), not analog pressure.

## Use it

Reference the project from another .NET project:

```xml
<ProjectReference Include="..\InUsb1\InUsb1.csproj" />
```

Or pack it and reference the package:

```powershell
dotnet pack InUsb1/InUsb1.csproj -c Release
dotnet add package InUsb1 --source InUsb1/bin/Release
```

Then read the pedal from C#:

```csharp
using InUsb1;

using var pedal = new PedalDevice();

// Subscribe first: this starts the reader and catches the pedal connecting.
pedal.Changed += reading =>
    Console.WriteLine($"{reading.Connected} {reading.Left} {reading.Middle} {reading.Right}");

// Or poll the current state whenever you need it.
PedalSnapshot now = pedal.Snapshot;
Console.WriteLine(now.Connected); // true once the pedal is found
```

`PedalSnapshot` carries:

- `Connected`, `Product`, `VendorId`, `ProductId`, `Revision`
- `Left`, `Middle`, `Right`, and `Pressed` (the three switches in order)
- `ReportLength`, `ReportHex`, `Report`, `ButtonCount`, `AnalogFields`

The reader starts lazily on the first `Snapshot` read or the first `Changed` subscription. It starts disconnected. When the pedal is found, `Snapshot` becomes connected with all three pedals released; every press or release report replaces it. If the pedal is unplugged, it goes back to disconnected and retries automatically. Call `Dispose()` (or use `using`) to stop the background thread.

`Changed` is raised on the background reader thread. Adding the first handler starts the reader, so subscribing straight after construction catches the initial connection. If the reader was already started by reading `Snapshot`, a new subscriber does not get a replay; read `Snapshot` for the current state. Exceptions thrown by a listener are ignored so a faulty consumer cannot stop the reader.

 