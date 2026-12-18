// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// Protocol references and third-party notices: see ATTRIBUTIONS.md and THIRD-PARTY-NOTICES.txt.

using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace LgWebOs.Client;

/// <summary>Connects to one configured TV and retains its verified pairing across address changes.</summary>
public sealed class TvConnection
	{
	private readonly string _host;
	private readonly int _port;
	private readonly string _pairingPath;
	private readonly Func<IPAddress, int, CancellationToken, Task<IReadOnlyList<IPAddress>>>? _discover;
	private readonly SemaphoreSlim _connect = new (1, 1);
	private int _failures;
	private DateTime _nextDiscovery;

	/// <summary>Uses the existing pairing for the configured host. A MAC enables IPv4 discovery for secure webOS connections.</summary>
	/// <param name="host">The configured television hostname or IPv4 address.</param>
	/// <param name="port">The webOS service port, typically 3001 for TLS or 3000 for plaintext.</param>
	/// <param name="pairingFolder">A private directory for this television's pairing record.</param>
	/// <param name="mac">Optional physical television MAC address to use for address recovery.</param>
	public TvConnection (string host, int port, string pairingFolder, byte[]? mac = null)
		: this (host, port, pairingFolder, mac == null ? null : DiscoverWithMac (mac)) { }

	internal TvConnection (string host, int port, string pairingFolder,
		Func<IPAddress, int, CancellationToken, Task<IReadOnlyList<IPAddress>>>? discover)
		{
		_host = host;
		_port = port;
		_discover = port == 3000 ? null : discover;
		using var sha = SHA256.Create ();
		string identity = BitConverter.ToString (sha.ComputeHash (Encoding.UTF8.GetBytes ($"{host.ToLowerInvariant ()}:{port}"))).Replace ("-", "");
		_pairingPath = Path.Combine (pairingFolder, identity + ".json");
		}

	/// <summary>Opens a webOS session, reusing the saved key and certificate pin if present.</summary>
	/// <param name="token">Cancellation token for the operation.</param>
	/// <param name="phase">Optional callback reporting connection or feedback phases.</param>
	/// <param name="appName">Application name displayed by the television during pairing.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	public async Task<TvProtocol> ConnectAsync (CancellationToken token, Action<string>? phase = null,
		string appName = "LG webOS Client")
		{
		await _connect.WaitAsync (token).ConfigureAwait (false);
		try
			{
			phase?.Invoke ("pairing read");
			Pairing? saved = File.Exists (_pairingPath) ? TvJson.Read<Pairing> (File.ReadAllBytes (_pairingPath)) : null;
			if (saved != null && (string.IsNullOrWhiteSpace (saved.Key) || _port == 3001 && string.IsNullOrWhiteSpace (saved.Pin)))
				throw new IOException ("Saved webOS pairing is incomplete.");

			string address = _host;
			if (_discover != null && HasPin (saved) && ParseIpv4 (saved?.LastAddress) is IPAddress last)
				address = last.ToString ();
			try
				{
				return await OpenAsync (address, saved, address != _host, token, phase, appName).ConfigureAwait (false);
				}
			catch (Exception error) when (_discover != null && HasPin (saved) && IsRetryable (error, token))
				{
				if (_failures < 2)
					_failures++;
				DateTime now = DateTime.UtcNow;
				IPAddress? seed = ParseIpv4 (address);
				if (_failures < 2 || now < _nextDiscovery || seed == null)
					throw;
				_nextDiscovery = now.AddSeconds (20);
				phase?.Invoke ("MAC address discovery");
				var candidates = await _discover (seed, _port, token).ConfigureAwait (false);
				foreach (var candidate in candidates.Where (ip => !ip.Equals (seed)).Distinct ().Take (4))
					{
					try
						{
						return await OpenAsync (candidate.ToString (), saved, true, token, phase, appName).ConfigureAwait (false);
						}
					catch (Exception candidateError) when (IsRetryable (candidateError, token)) { }
					}
				throw;
				}
			}
		finally { _connect.Release (); }
		}

	private async Task<TvProtocol> OpenAsync (string address, Pairing? saved, bool recovering, CancellationToken token,
		Action<string>? phase, string appName)
		{
		var (protocol, pairing) = await TvProtocol.OpenAsync (address, _port, saved, token, phase, appName, recovering).ConfigureAwait (false);
		try
			{
			token.ThrowIfCancellationRequested ();
			if (recovering && pairing.Key != saved!.Key)
				throw new IOException ("The TV did not retain its saved webOS pairing at the discovered address.");
			pairing.LastAddress = address == _host ? null : address;
			if (saved == null || saved.Key != pairing.Key || saved.LastAddress != pairing.LastAddress)
				{
				phase?.Invoke ("pairing persistence");
				TvJson.WriteAtomically (_pairingPath, pairing);
				}
			_failures = 0;
			_nextDiscovery = DateTime.MinValue;
			return protocol;
			}
		catch
			{
			protocol.Dispose ();
			throw;
			}
		}

	private static Func<IPAddress, int, CancellationToken, Task<IReadOnlyList<IPAddress>>> DiscoverWithMac (byte[] mac)
		{
		byte[] target = (byte[])mac.Clone ();
		return (seed, port, token) => TvMacDiscovery.FindAsync (seed, port, target, token);
		}

	private static bool HasPin (Pairing? saved)
		{
		if (string.IsNullOrWhiteSpace (saved?.Pin))
			return false;
		try
			{
			return Convert.FromBase64String (saved!.Pin!).Length == 32;
			}
		catch (FormatException) { return false; }
		}

	private static IPAddress? ParseIpv4 (string? text) =>
		IPAddress.TryParse (text, out var address) && address.AddressFamily == AddressFamily.InterNetwork ? address : null;

	private static bool IsRetryable (Exception error, CancellationToken token) => !token.IsCancellationRequested &&
		error is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException or SerializationException;
	}