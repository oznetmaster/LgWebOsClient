# LgWebOsClient

Independent LG webOS television local network control for .NET 10 and .NET Framework 4.7.2.

Install the [NuGet package](https://www.nuget.org/packages/LgWebOsClient).

## Connect and read a television

```csharp
using LgWebOs.Client;

var connection = new TvConnection("tv.example.net", 3001, pairingDirectory);
using var tv = await connection.ConnectAsync(cancellationToken);
TvFeedback feedback = await tv.ReadFeedbackAsync(cancellationToken);
TvInput[] inputs = await tv.GetHdmiInputsAsync(cancellationToken);
```

The first connection requires confirmation on the television. Each television has its own pairing record under the supplied directory. Keep that directory private. Port 3001 uses encrypted webOS communication with certificate pinning.

Commands are issued sequentially per connected session. Use a different connection/session for each TV. Feedback fields are nullable when an endpoint or value is unavailable.

In the `1.1.0-standby.1` prerelease, `TvFeedback.RawPowerState` preserves the exact reported power-state text, including an unrecognized state. `PowerRejection` identifies a rejected power query. `TvProtocol.Rejections` reports the latest rejection by endpoint for the current session. Treat `TvCommandException.DeviceError` as untrusted diagnostic text and avoid logging it verbatim.

## Power and input

Use a reported input ID from GetHdmiInputsAsync with SetInputAsync. TurnOffAsync requests standby. To wake a television which supports Wake-on-LAN, parse its MAC address using TryMac and pass the resulting bytes and an appropriate local IPv4 destination to WakeAsync.

If the physical TV MAC is supplied to TvConnection and the configured IPv4 address stops answering, the client can recover its changed local address after connection failures. A previously saved certificate and key must still match. The original pairing record is retained.

## Audio

ReadAudioAsync returns the reported volume and mute. SetVolumeAsync, ChangeVolumeAsync and SetMuteAsync control the TV audio. GetSoundOutputAsync and SetSoundOutputAsync support model-dependent speaker selection including tv_speaker, external_arc and external_optical.

See the [API documentation](https://oznetmaster.github.io/LgWebOsClient/), [changelog](CHANGELOG.md) and [attributions](ATTRIBUTIONS.md).
