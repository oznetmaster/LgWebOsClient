// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// Protocol references and third-party notices: see ATTRIBUTIONS.md and THIRD-PARTY-NOTICES.txt.

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace LgWebOs.Client;

/// <summary>A connected LG webOS SSAP session. Dispose it when finished; make one request at a time.</summary>
public sealed class TvProtocol : IDisposable
	{
	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds (5);
	private readonly TvSocket _socket;
	private int _requestNumber;
	private bool _alternateAudio;
	private TvCommandException? _powerRejection;

	/// <summary>Latest rejection per endpoint on this connection, including requests with a successful fallback. No registration data.</summary>
	/// <value>The current session's latest rejection for each endpoint.</value>
	public IReadOnlyDictionary<string, TvCommandException> Rejections => _rejections;

	private readonly Dictionary<string, TvCommandException> _rejections = new ();
	private string? _soundOutputEndpoint = "com.webos.service.apiadapter/audio/getSoundOutput";

	private TvProtocol (TvSocket socket) => _socket = socket;

	/// <summary>Connects and registers with a television, preserving its pairing record for future sessions.</summary>
	/// <param name="host">The target device hostname or IP address.</param>
	/// <param name="port">The target protocol port.</param>
	/// <param name="folder">Private directory containing saved pairing records.</param>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <param name="phase">Optional callback reporting connection or feedback phases.</param>
	/// <param name="appName">Application name displayed by the television during pairing.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public static async Task<TvProtocol> ConnectAsync (string host, int port, string folder, CancellationToken token, Action<string>? phase = null,
		string appName = "LG webOS Client")
		{
		var connection = new TvConnection (host, port, folder);
		return await connection.ConnectAsync (token, phase, appName).ConfigureAwait (false);
		}

	internal static async Task<(TvProtocol Protocol, Pairing Pairing)> OpenAsync (string host, int port, Pairing? saved,
		CancellationToken token, Action<string>? phase, string appName, bool recovering)
		{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (RequestTimeout);
		phase?.Invoke ("WebSocket upgrade");
		var socket = await TvSocket.ConnectAsync (host, port, saved?.Pin, deadline.Token).ConfigureAwait (false);
		var protocol = new TvProtocol (socket);
		try
			{
			phase?.Invoke ("SSAP registration");
			var registered = await protocol.RegisterAsync (saved?.Key, appName, token, recovering).ConfigureAwait (false);
			return (protocol, new Pairing { Key = registered, Pin = socket.Fingerprint });
			}
		catch
			{
			protocol.Dispose ();
			throw;
			}
		}

	private async Task<string> RegisterAsync (string? key, string appName, CancellationToken token, bool recovering)
		{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (key == null ? TimeSpan.FromSeconds (90) : RequestTimeout);
		const string id = "register";
		var request = new Envelope<Registration>
			{
			Type = "register",
			Id = id,
			Payload = new Registration { Key = key, Manifest = new RegistrationManifest (appName) }
			};
		await _socket.SendTextAsync (TvJson.Write (request), deadline.Token).ConfigureAwait (false);
		while (true)
			{
			var response = await ReadAsync (deadline.Token).ConfigureAwait (false);
			if (response.Id != id)
				continue;
			if (response.Type == "error")
				throw new TvCommandException ("register", response.Error);
			if (response.Type == "registered")
				return response.Payload?.ClientKey is { Length: > 0 } approved ? approved :
					throw new IOException ("The TV did not return a webOS pairing key.");
			if (recovering && response.Type == "response" && response.Payload?.PairingType == "PROMPT")
				throw new IOException ("The TV did not accept the saved webOS pairing at its discovered address.");
			}
		}

	/// <summary>Reads the HDMI inputs advertised by the television.</summary>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task<TvInput[]> GetHdmiInputsAsync (CancellationToken token)
		=> HdmiInputs ((await RequestAsync ("tv/getExternalInputList", token).ConfigureAwait (false)).Devices ?? Array.Empty<TvInput> ());

	/// <summary>Filters and deduplicates HDMI input definitions with usable application identifiers.</summary>
	/// <param name="inputs">The advertised input definitions to examine.</param>
	/// <returns>The deduplicated HDMI definitions.</returns>
	public static TvInput[] HdmiInputs (IEnumerable<TvInput> inputs)
		=> inputs.Where (input => input != null && input.IsHdmi && !string.IsNullOrWhiteSpace (input.AppId))
			.GroupBy (input => input.Id!, StringComparer.OrdinalIgnoreCase)
			.Select (group => group.First ())
			.OrderBy (input => input.Id, StringComparer.OrdinalIgnoreCase)
			.ToArray ();

	/// <summary>Reads the foreground application, power, volume and mute feedback.</summary>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <param name="phase">Optional callback reporting connection or feedback phases.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task<TvFeedback> ReadFeedbackAsync (CancellationToken token, Action<string>? phase = null)
		{
		phase?.Invoke ("active input read");
		string? app = await ReadForegroundAsync (token).ConfigureAwait (false);
		string? power = null;
		phase?.Invoke ("power state read");
		if (_powerRejection == null)
			try
				{
				power = (await RequestAsync ("com.webos.service.tvpower/power/getPowerState", token).ConfigureAwait (false)).State;
				}
			catch (TvCommandException rejection)
				{
				_powerRejection = rejection;
				}
		phase?.Invoke ("audio state read");
		(int? volume, bool? mute) = await ReadAudioAsync (token).ConfigureAwait (false);
		return new TvFeedback (app, power, _powerRejection, volume, mute);
		}

	/// <summary>Reads the active app ID, including the HDMI input app when one is selected.</summary>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task<string?> ReadForegroundAsync (CancellationToken token)
		{
		try
			{
			return (await RequestAsync ("com.webos.applicationManager/getForegroundAppInfo", token).ConfigureAwait (false)).AppId;
			}
		catch (TvCommandException) { return null; }
		}

	/// <summary>Reads volume and mute using the available audio feedback endpoint.</summary>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A nullable volume and mute pair.</returns>
	public async Task<(int? Volume, bool? Muted)> ReadAudioAsync (CancellationToken token)
		{
		(int? Volume, bool? Muted) primary = default;
		if (!_alternateAudio)
			try
				{
				TvPayload audio = await RequestAsync ("audio/getStatus", token).ConfigureAwait (false);
				primary = ReadAudioValues (audio);
				if (primary.Volume.HasValue && primary.Muted.HasValue)
					return primary;
				}
			catch (TvCommandException) { _alternateAudio = true; }
		try
			{
			var fallback = ReadAudioValues (await RequestAsync ("audio/getVolume", token).ConfigureAwait (false));
			return (fallback.Item1 ?? primary.Volume, fallback.Item2 ?? primary.Muted);
			}
		catch (TvCommandException)
			{
			return primary;
			}
		}

	internal static (int?, bool?) ReadAudioValues (TvPayload payload)
		{
		int? volume = payload.VolumeStatus?.Volume ?? payload.Volume;
		return (volume is >= 0 and <= 100 ? volume : null,
			payload.VolumeStatus?.Muted ?? payload.VolumeStatus?.MuteStatus ?? payload.Muted ?? payload.Mute ?? payload.MuteStatus);
		}

	internal static TvPower? ParsePower (string? response, bool foregroundAvailable)
		=> response?.Trim ().ToUpperInvariant () switch
			{
				"ACTIVE" or "SCREEN OFF" or "SCREEN SAVER" or "SCREENSAVER" => TvPower.On,
				"POWER OFF" or "SUSPEND" or "STANDBY" => TvPower.Off,
				"ACTIVE STANDBY" => null,
				null when foregroundAvailable => TvPower.On,
				_ => null
				};

	/// <summary>Selects a reported input ID.</summary>
	/// <param name="input">The device-reported input identifier.</param>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public Task SetInputAsync (string input, CancellationToken token)
		=> RequestAsync ("tv/switchInput", token, new ()
			{
			InputId = input
			});

	/// <summary>Requests an absolute volume from zero to 100.</summary>
	/// <param name="volume">The requested device volume.</param>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public Task SetVolumeAsync (int volume, CancellationToken token)
		=> RequestAsync ("audio/setVolume", token, new ()
			{
			Volume = volume
			});

	/// <summary>Requests one relative volume step in the selected direction.</summary>
	/// <param name="up">True for volume up, false for volume down.</param>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public Task ChangeVolumeAsync (bool up, CancellationToken token)
		=> RequestAsync (up ? "audio/volumeUp" : "audio/volumeDown", token);

	/// <summary>Requests an absolute mute state.</summary>
	/// <param name="mute">The requested mute state.</param>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public Task SetMuteAsync (bool mute, CancellationToken token)
		=> RequestAsync ("audio/setMute", token, new ()
			{
			Mute = mute
			});

	/// <summary>Reads the active sound output identifier when the television reports it.</summary>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task<string?> GetSoundOutputAsync (CancellationToken token)
		{
		while (_soundOutputEndpoint is string endpoint)
			{
			try
				{
				return (await RequestAsync (endpoint, token).ConfigureAwait (false)).SoundOutput;
				}
			catch (TvCommandException)
				{
				_soundOutputEndpoint = endpoint == "audio/getSoundOutput" ? null : "audio/getSoundOutput";
				}
			}
		return null;
		}

	/// <summary>Selects a reported sound output identifier, such as external_arc.</summary>
	/// <param name="output">The sound output identifier to select.</param>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task SetSoundOutputAsync (string output, CancellationToken token)
		{
		if (string.IsNullOrWhiteSpace (output))
			throw new ArgumentException ("Enter a webOS sound output.", nameof (output));
		var arguments = new RequestArguments { Output = output };
		try
			{
			await RequestAsync ("com.webos.service.apiadapter/audio/changeSoundOutput", token, arguments).ConfigureAwait (false);
			}
		catch (TvCommandException) { await RequestAsync ("audio/changeSoundOutput", token, arguments).ConfigureAwait (false); }
		}

	/// <summary>Requests TV standby and returns whether the command was acknowledged.</summary>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task<bool> TurnOffAsync (CancellationToken token)
		=> (await RequestAsync ("system/turnOff", token).ConfigureAwait (false)).ReturnValue == true;

	private async Task<TvPayload> RequestAsync (string endpoint, CancellationToken token, RequestArguments? arguments = null)
		{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource (token);
		deadline.CancelAfter (RequestTimeout);
		string id = (++_requestNumber).ToString (CultureInfo.InvariantCulture);
		var request = new Envelope<RequestArguments>
			{
			Type = "request",
			Id = id,
			Uri = "ssap://" + endpoint,
			Payload = arguments ?? new ()
			};
		await _socket.SendTextAsync (TvJson.Write (request), deadline.Token).ConfigureAwait (false);
		while (true)
			{
			Envelope<TvPayload> response = await ReadAsync (deadline.Token).ConfigureAwait (false);
			if (response.Id != id)
				continue;
			var payload = response.Payload;
			if (response.Type == "error" || payload?.ReturnValue == false)
				{
				var rejection = new TvCommandException (endpoint, response.Error);
				_rejections[endpoint] = rejection;
				throw rejection;
				}
			if (response.Type != "response" || payload == null)
				throw new IOException ("Invalid SSAP reply.");
			return payload;
			}
		}

	private async Task<Envelope<TvPayload>> ReadAsync (CancellationToken token)
		=> TvJson.Read<Envelope<TvPayload>> (await _socket.ReadTextAsync (token).ConfigureAwait (false));

	/// <summary>Parses a six-byte unicast MAC address in colon, hyphen, or compact notation.</summary>
	/// <param name="text">The hexadecimal MAC address text.</param>
	/// <param name="mac">The six-byte MAC address.</param>
	/// <returns>True when the MAC address is usable for wake or discovery.</returns>
	public static bool TryMac (string text, out byte[] mac)
		{
		mac = new byte[6];
		string digits = text.Trim ().Replace (":", "").Replace ("-", "");
		if (digits.Length != 12)
			return false;
		for (int i = 0; i < mac.Length; i++)
			if (!byte.TryParse (digits.Substring (i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mac[i]))
				return false;
		return (mac[0] & 1) == 0 && mac.Any (b => b != 0);
		}

	internal static byte[] CreateWakePacket (byte[] mac)
		{
		if (mac.Length != 6)
			throw new ArgumentException ("Expected six MAC address octets.", nameof (mac));
		byte[] packet = new byte[102];
		for (int i = 0; i < 6; i++)
			packet[i] = 255;
		for (int i = 6; i < packet.Length; i += 6)
			Buffer.BlockCopy (mac, 0, packet, i, 6);
		return packet;
		}

	/// <summary>Sends three Wake-on-LAN magic packets to the destination IPv4 address.</summary>
	/// <param name="mac">The six-byte MAC address.</param>
	/// <param name="destination">The IPv4 wake packet destination.</param>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public static async Task WakeAsync (byte[] mac, IPAddress destination, CancellationToken token)
		{
		using var udp = new UdpClient (AddressFamily.InterNetwork) { EnableBroadcast = true };
		byte[] data = CreateWakePacket (mac);
		var endpoint = new IPEndPoint (destination, 9);
		for (int attempt = 0; attempt < 3; attempt++)
			{
			if (attempt != 0)
				await Task.Delay (250, token).ConfigureAwait (false);
			token.ThrowIfCancellationRequested ();
			await udp.SendAsync (data, data.Length, endpoint).ConfigureAwait (false);
			}
		}

	/// <summary>Closes the connected session and underlying transport.</summary>
	public void Dispose () => _socket.Dispose ();
	}

/// <summary>Indicates that the television rejected an SSAP request.</summary>
public sealed class TvCommandException : IOException
	{
	internal TvCommandException (string endpoint, string? error) : base ($"The TV rejected the SSAP {endpoint} command.")
		{
		PairingRejected = endpoint == "register" && error != null;
		if (endpoint != "register")
			{
			DeviceError = error;
			}
		}

	/// <summary>Untrusted diagnostic text from the TV for non-registration commands. Do not log verbatim.</summary>
	/// <value>The device's error text, or null when absent or excluded for registration.</value>
	public string? DeviceError
		{
		get;
		}

	/// <summary>Indicates that registration reported an error for an existing pairing.</summary>
	/// <value>Indicates that registration reported an error for an existing pairing.</value>
	public bool PairingRejected
		{
		get;
		}
	}

/// <summary>Reported television power state.</summary>
public enum TvPower
	{
	/// <summary>The television is in standby or off.</summary>
	Off,
	/// <summary>The television is active, including screen-off and screensaver modes.</summary>
	On
	}

/// <summary>A snapshot of the feedback returned by a television. Missing fields are null.</summary>
public sealed class TvFeedback
	{
	internal TvFeedback (string? foreground, string? rawPower, TvCommandException? rejection, int? volume, bool? mute)
		{
		Foreground = foreground;
		RawPowerState = rawPower;
		PowerRejection = rejection;
		Power = TvProtocol.ParsePower (rawPower, rejection != null && !string.IsNullOrEmpty (foreground));
		Volume = volume;
		Muted = mute;
		}
	/// <summary>The active application ID, if available.</summary>
	/// <value>The active application ID, if available.</value>
	public string? Foreground
		{
		get;
		}
	/// <summary>Exact state field before normalization, including ambiguous or unrecognized states. Null when absent.</summary>
	/// <value>The original power-state string, or null when no state was returned.</value>
	public string? RawPowerState
		{
		get;
		}

	/// <summary>Rejection responsible for the foreground fallback on this connection, if any.</summary>
	/// <value>The power query rejection, or null when the query was not rejected.</value>
	public TvCommandException? PowerRejection
		{
		get;
		}

	/// <summary>The reported power state, if available.</summary>
	/// <value>The reported power state, if available.</value>
	public TvPower? Power
		{
		get;
		}
	/// <summary>The reported volume from zero to 100, if available.</summary>
	/// <value>The reported volume from zero to 100, if available.</value>
	public int? Volume
		{
		get;
		}
	/// <summary>The reported mute state, if available.</summary>
	/// <value>The reported mute state, if available.</value>
	public bool? Muted
		{
		get;
		}
	}

/// <summary>Reads and atomically writes JSON model records using System.Text.Json.</summary>
public static class TvJson
	{
	private static readonly JsonSerializerOptions Options = new ()
		{
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		MaxDepth = 64
		};

	/// <summary>Deserializes UTF-8 JSON into a typed model.</summary>
	/// <typeparam name="T">The JSON model type.</typeparam>
	/// <param name="bytes">The UTF-8 encoded JSON data.</param>
	/// <returns>The deserialized model.</returns>
	public static T Read<T> (byte[] bytes)
		{
		try
			{
			return JsonSerializer.Deserialize<T> (bytes, Options) ?? throw new SerializationException ("Empty JSON record.");
			}
		catch (JsonException error)
			{
			throw new SerializationException ("Invalid JSON record.", error);
			}
		}

	internal static byte[] Write<T> (T value) => JsonSerializer.SerializeToUtf8Bytes (value, Options);

	/// <summary>Writes a typed JSON model to a file using a temporary file and atomic replacement.</summary>
	/// <typeparam name="T">The JSON model type.</typeparam>
	/// <param name="path">The destination file path.</param>
	/// <param name="value">The model to serialize.</param>
	public static void WriteAtomically<T> (string path, T value)
		{
		Directory.CreateDirectory (Path.GetDirectoryName (path)!);
		string temporary = path + "." + Guid.NewGuid ().ToString ("N") + ".tmp";
		byte[] contents = Write (value);
		try
			{
			using (var file = new FileStream (temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
				file.Write (contents, 0, contents.Length);
				file.Flush (true);
				}
			if (File.Exists (path))
				File.Replace (temporary, path, null);
			else
				File.Move (temporary, path);
			}
		finally
			{
			Array.Clear (contents, 0, contents.Length);
			if (File.Exists (temporary))
				File.Delete (temporary);
			}
		}
	}

internal sealed class Envelope<T>
	{
	[JsonPropertyName ("type")]
	public string? Type
		{
		get; set;
		}
	[JsonPropertyName ("id")]
	public string? Id
		{
		get; set;
		}
	[JsonPropertyName ("uri")]
	public string? Uri
		{
		get; set;
		}
	[JsonPropertyName ("error")]
	public string? Error
		{
		get; set;
		}
	[JsonPropertyName ("payload")]
	public T? Payload
		{
		get; set;
		}
	}

internal sealed class Pairing
	{
	[JsonPropertyName ("key")]
	public string? Key
		{
		get; set;
		}
	[JsonPropertyName ("pin")]
	public string? Pin
		{
		get; set;
		}
	[JsonPropertyName ("lastAddress")]
	public string? LastAddress
		{
		get; set;
		}
	}

internal sealed class Registration
	{
	[JsonPropertyName ("client-key")]
	public string? Key
		{
		get; set;
		}
	[JsonPropertyName ("pairingType")] public string PairingType { get; set; } = "PROMPT";
	[JsonPropertyName ("forcePairing")]
	public bool ForcePairing
		{
		get; set;
		}
	[JsonPropertyName ("manifest")]
	public RegistrationManifest? Manifest
		{
		get; set;
		}
	}

internal sealed class RegistrationManifest
	{
	internal RegistrationManifest (string appName) => Names = new () { [""] = appName };
	[JsonPropertyName ("manifestVersion")] public int Version { get; set; } = 1;
	[JsonPropertyName ("appVersion")] public string AppVersion { get; set; } = "1.0";
	[JsonPropertyName ("localizedAppNames")]
	public Dictionary<string, string> Names
		{
		get; set;
		}
	[JsonPropertyName ("permissions")]
	public string[] Permissions
		{
		get; set;
		} =
		new[] { "READ_RUNNING_APPS", "READ_CURRENT_CHANNEL", "READ_INPUT_DEVICE_LIST", "CONTROL_INPUT_TV", "CONTROL_DISPLAY", "LAUNCH",
		 "READ_POWER_STATE", "CONTROL_POWER", "CONTROL_AUDIO" };
	}

internal sealed class RequestArguments
	{
	[JsonPropertyName ("inputId")]
	public string? InputId
		{
		get; set;
		}
	[JsonPropertyName ("volume")]
	public int? Volume
		{
		get; set;
		}
	[JsonPropertyName ("mute")]
	public bool? Mute
		{
		get; set;
		}
	[JsonPropertyName ("output")]
	public string? Output
		{
		get; set;
		}
	}

internal sealed class TvPayload
	{
	[JsonPropertyName ("pairingType")]
	public string? PairingType
		{
		get; set;
		}
	[JsonPropertyName ("returnValue")]
	public bool? ReturnValue
		{
		get; set;
		}
	[JsonPropertyName ("client-key")]
	public string? ClientKey
		{
		get; set;
		}
	[JsonPropertyName ("appId")]
	public string? AppId
		{
		get; set;
		}
	[JsonPropertyName ("state")]
	public string? State
		{
		get; set;
		}
	[JsonPropertyName ("volume")]
	public int? Volume
		{
		get; set;
		}
	[JsonPropertyName ("muted")]
	public bool? Muted
		{
		get; set;
		}
	[JsonPropertyName ("mute")]
	public bool? Mute
		{
		get; set;
		}
	[JsonPropertyName ("muteStatus")]
	public bool? MuteStatus
		{
		get; set;
		}
	[JsonPropertyName ("volumeStatus")]
	public TvVolume? VolumeStatus
		{
		get; set;
		}
	[JsonPropertyName ("devices")]
	public TvInput[]? Devices
		{
		get; set;
		}
	[JsonPropertyName ("soundOutput")]
	public string? SoundOutput
		{
		get; set;
		}
	}

internal sealed class TvVolume
	{
	[JsonPropertyName ("volume")]
	public int? Volume
		{
		get; set;
		}
	[JsonPropertyName ("muted")]
	public bool? Muted
		{
		get; set;
		}
	[JsonPropertyName ("muteStatus")]
	public bool? MuteStatus
		{
		get; set;
		}
	}

/// <summary>An external input advertised by a television.</summary>
public sealed class TvInput
	{
	/// <summary>The advertised input id, if available.</summary>
	/// <value>The advertised input id, if available.</value>
	[JsonPropertyName ("id")]
	[JsonInclude]
	public string? Id
		{
		get; internal set;
		}
	/// <summary>The advertised input appId, if available.</summary>
	/// <value>The advertised input appId, if available.</value>
	[JsonPropertyName ("appId")]
	[JsonInclude]
	public string? AppId
		{
		get; internal set;
		}
	/// <summary>The advertised input label, if available.</summary>
	/// <value>The advertised input label, if available.</value>
	[JsonPropertyName ("label")]
	[JsonInclude]
	public string? Label
		{
		get; internal set;
		}

	internal bool IsHdmi => Id != null && Id.StartsWith ("HDMI", StringComparison.OrdinalIgnoreCase) &&
		Id.Length <= 16 && Id.All (c => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_');
	}