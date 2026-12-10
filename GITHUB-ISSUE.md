# `BLeBeacon.TryParse` misreads the device name (uses a length-prefixed reader on raw bytes)

## Description

`BLeBeacon.TryParse` reads the trailing device-name field with `ReadString`, which is a
**length-prefixed** reader — it consumes a leading `UInt8` as the string length before
reading the bytes:

```csharp
// ShortDev.Microsoft.ConnectedDevices/Transports/Bluetooth/BLeBeacon.cs
data = new(
    deviceType,
    reader.ReadPhysicalAddress(),
    reader.ReadString((int)(reader.Stream.Length - reader.Stream.Position - 1)) // <-- bug
);
```

The beacon layout is:

```
[scenario(1)][deviceType(1)][versionFlags(1)][deviceStatus(1)][MAC(6)][name(N)]
```

The name field is **raw UTF-8 bytes** (no length prefix, no null terminator) — exactly
`Stream.Length - Stream.Position` bytes. `ReadString` instead interprets the **first name
byte as a length**, so the name is misparsed. The extra `- 1` only partially masks this for
short ASCII names; it does not make the parse correct.

## Impact

The name is misparsed: `ReadString` consumes the leading name byte as a string length, so
the name comes back wrong. ASCII names lose a character; multi-byte UTF-8 names (CJK, emoji,
accented characters, …) are corrupted into invalid UTF-8. The peer then fails to connect, so
Nearby Sharing silently breaks for any device whose name isn't ASCII.

`ToArray()` writes the raw name (`deviceNameBuffer[..deviceNameLength]`), so the round-trip
is asymmetric: the writer emits raw bytes, the reader expects a length prefix.

## Expected behavior

Read the name as raw bytes and UTF-8 decode it:

```csharp
var macAddress = reader.ReadPhysicalAddress();
int nameLength = (int)(reader.Stream.Length - reader.Stream.Position);
byte[] nameBuffer = new byte[nameLength];
reader.ReadBytes(nameBuffer);

data = new(
    deviceType,
    macAddress,
    Encoding.UTF8.GetString(nameBuffer)
);
```

## Related issue

`ToArray()` also has `// ToDo: Don't crop characters wider that 2 bytes!` — cropping at
`Constants.BLeBeaconDeviceNameMaxByteLength` (17) can cut a multi-byte character in half.

Suggested fix (crop at a UTF-8 character boundary, never inside a code point):

```csharp
ReadOnlySpan<byte> deviceNameBuffer = Encoding.UTF8.GetBytes(DeviceName);
int cut = Math.Min(deviceNameBuffer.Length, Constants.BLeBeaconDeviceNameMaxByteLength);
while (cut > 0 && (deviceNameBuffer[cut - 1] & 0xC0) == 0x80)
    cut--; // back up over continuation bytes
writer.Write(deviceNameBuffer[..cut]);
```

Both fixes together make the beacon name round-trip byte-for-byte and interoperate with
Windows' native Nearby Sharing even for non-ASCII device names.
