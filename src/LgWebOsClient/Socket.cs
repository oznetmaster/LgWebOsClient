// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// Protocol references and third-party notices: see ATTRIBUTIONS.md and THIRD-PARTY-NOTICES.txt.

using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Text;

namespace LgWebOs.Client;

// SSAP uses one text message per JSON envelope. SslStream permits per-TV certificate pinning
// on the .NET Framework/Mono target without changing process-wide TLS policy.
internal sealed class TvSocket : IDisposable
	{
	private const int MaxMessage = 512 * 1024;
	private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
	private readonly TcpClient _tcp;
	private readonly Stream _stream;
	internal string? Fingerprint
		{
		get;
		}

	private TvSocket (TcpClient tcp, Stream stream, string? fingerprint)
		{
		_tcp = tcp;
		_stream = stream;
		Fingerprint = fingerprint;
		}

	internal static async Task<TvSocket> ConnectAsync (string host, int port, string? expectedPin, CancellationToken token)
		{
		var tcp = new TcpClient ();
		Stream? stream = null;
		using var cancel = token.Register (tcp.Dispose);
		try
			{
			await tcp.ConnectAsync (host, port).ConfigureAwait (false);
			stream = tcp.GetStream ();
			string? fingerprint = null;
			if (port != 3000)
				{
				var tls = new SslStream (stream, false, (_, certificate, _, _) =>
					{
						if (certificate == null)
							return false;
						using var sha = SHA256.Create ();
						fingerprint = Convert.ToBase64String (sha.ComputeHash (certificate.GetRawCertData ()));
						return expectedPin == null || StringComparer.Ordinal.Equals (expectedPin, fingerprint);
					});
				stream = tls;
				await tls.AuthenticateAsClientAsync (host, null, SslProtocols.None, false).ConfigureAwait (false);
				}
			string key = Convert.ToBase64String (Random (16));
			string authority = new UriBuilder ("ws", host, port).Uri.Authority;
			byte[] request = Encoding.ASCII.GetBytes ($"GET / HTTP/1.1\r\nHost: {authority}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\n\r\n");
			await stream.WriteAsync (request, 0, request.Length, token).ConfigureAwait (false);
			string headers = await ReadHeadersAsync (stream, token).ConfigureAwait (false);
			ValidateUpgrade (headers, key);
			token.ThrowIfCancellationRequested ();
			return new TvSocket (tcp, stream, fingerprint);
			}
		catch
			{
			tcp.Dispose ();
			stream?.Dispose ();
			throw;
			}
		}

	private static async Task<string> ReadHeadersAsync (Stream stream, CancellationToken token)
		{
		byte[] headers = new byte[8192];
		for (int count = 0; count < headers.Length; count++)
			{
			await ReadExactlyAsync (stream, headers, count, 1, token).ConfigureAwait (false);
			if (count >= 3 && headers[count - 3] == 13 && headers[count - 2] == 10 &&
				headers[count - 1] == 13 && headers[count] == 10)
				return Encoding.ASCII.GetString (headers, 0, count + 1);
			}
		throw new IOException ("The TV's WebSocket upgrade headers exceeded the limit.");
		}

	internal static void ValidateUpgrade (string raw, string key)
		{
		string[] lines = raw.Split (new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
		if (lines.Length == 0 || !lines[0].StartsWith ("HTTP/1.1 101 ", StringComparison.Ordinal))
			throw new IOException ("The TV did not accept the WebSocket upgrade.");
		var headers = new Dictionary<string, string> (StringComparer.OrdinalIgnoreCase);
		foreach (string line in lines.Skip (1))
			{
			int separator = line.IndexOf (':');
			if (separator < 1)
				throw new IOException ("Invalid WebSocket upgrade header.");
			string name = line.Substring (0, separator);
			string value = line.Substring (separator + 1).Trim ();
			headers[name] = headers.TryGetValue (name, out string? prior) ? prior + "," + value : value;
			}
		bool HasToken (string name, string value) =>
			headers.TryGetValue (name, out string? values) && values.Split (',').Any (v => v.Trim ().Equals (value, StringComparison.OrdinalIgnoreCase));
		using var sha = SHA1.Create (); // Required by RFC 6455 for this handshake, independent of TLS.
		string accept = Convert.ToBase64String (sha.ComputeHash (Encoding.ASCII.GetBytes (key + WebSocketGuid)));
		if (!HasToken ("Connection", "upgrade") || !HasToken ("Upgrade", "websocket") ||
			!headers.TryGetValue ("Sec-WebSocket-Accept", out string? received) || received != accept ||
			headers.ContainsKey ("Sec-WebSocket-Extensions") || headers.ContainsKey ("Sec-WebSocket-Protocol"))
			throw new IOException ("The WebSocket upgrade response could not be verified.");
		}

	internal Task SendTextAsync (byte[] payload, CancellationToken token) => SendAsync (1, payload, token);

	internal async Task<byte[]> ReadTextAsync (CancellationToken token)
		{
		using var cancel = token.Register (_tcp.Dispose);
		using var message = new MemoryStream ();
		bool continued = false;
		byte[] header = new byte[8];
		while (true)
			{
			await ReadExactlyAsync (_stream, header, 0, 2, token).ConfigureAwait (false);
			bool last = (header[0] & 128) != 0;
			int opcode = header[0] & 15;
			int length = header[1] & 127;
			if ((header[0] & 112) != 0 || (header[1] & 128) != 0 || (opcode >= 8 && (length > 125 || !last)))
				throw new IOException ("The TV sent an invalid WebSocket frame.");
			if (length is 126 or 127)
				{
				int size = length == 126 ? 2 : 8;
				await ReadExactlyAsync (_stream, header, 0, size, token).ConfigureAwait (false);
				ulong decoded = 0;
				for (int i = 0; i < size; i++)
					decoded = (decoded << 8) | header[i];
				if (decoded > MaxMessage || decoded < (size == 2 ? 126u : 65536u))
					throw new IOException ("The TV sent an invalid WebSocket frame length.");
				length = (int)decoded;
				}
			if (message.Length + length > MaxMessage)
				throw new IOException ("The TV's WebSocket message exceeded the limit.");
			byte[] bytes = new byte[length];
			await ReadExactlyAsync (_stream, bytes, 0, bytes.Length, token).ConfigureAwait (false);
			switch (opcode)
				{
				case 8:
					throw new EndOfStreamException ("The TV closed the WebSocket.");
				case 9:
					await SendAsync (10, bytes, token).ConfigureAwait (false);
					continue;
				case 10:
					continue;
				case 1 when !continued:
				case 0 when continued:
					message.Write (bytes, 0, bytes.Length);
					if (last)
						return message.ToArray ();
					continued = true;
					break;
				default:
					throw new IOException ("Expected a WebSocket text message.");
				}
			}
		}

	private async Task SendAsync (int opcode, byte[] payload, CancellationToken token)
		{
		using var cancel = token.Register (_tcp.Dispose);
		if (payload.Length > ushort.MaxValue)
			throw new ArgumentOutOfRangeException (nameof (payload));
		int maskOffset = payload.Length < 126 ? 2 : 4;
		byte[] frame = new byte[maskOffset + 4 + payload.Length];
		frame[0] = (byte)(128 | opcode);
		frame[1] = (byte)(128 | (maskOffset == 2 ? payload.Length : 126));
		if (maskOffset == 4)
			{
			frame[2] = (byte)(payload.Length >> 8);
			frame[3] = (byte)payload.Length;
			}
		byte[] mask = Random (4);
		Buffer.BlockCopy (mask, 0, frame, maskOffset, 4);
		for (int i = 0; i < payload.Length; i++)
			frame[maskOffset + 4 + i] = (byte)(payload[i] ^ mask[i % 4]);
		await _stream.WriteAsync (frame, 0, frame.Length, token).ConfigureAwait (false);
		}

	private static byte[] Random (int count)
		{
		using var rng = RandomNumberGenerator.Create ();
		var bytes = new byte[count];
		rng.GetBytes (bytes);
		return bytes;
		}

	private static async Task ReadExactlyAsync (Stream stream, byte[] buffer, int offset, int length, CancellationToken token)
		{
		while (length > 0)
			{
			int read = await stream.ReadAsync (buffer, offset, length, token).ConfigureAwait (false);
			if (read == 0)
				throw new EndOfStreamException ("The TV closed the WebSocket.");
			offset += read;
			length -= read;
			}
		}

	public void Dispose ()
		{
		_tcp.Dispose ();
		_stream.Dispose ();
		}
	}