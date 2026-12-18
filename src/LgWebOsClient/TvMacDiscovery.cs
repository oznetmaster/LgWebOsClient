// Copyright © 2026 Neil Colvin.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// Protocol references and third-party notices: see ATTRIBUTIONS.md and THIRD-PARTY-NOTICES.txt.

using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LgWebOs.Client;

internal static class TvMacDiscovery
	{
	internal static async Task<IReadOnlyList<IPAddress>> FindAsync (IPAddress seed, int port, byte[] mac, CancellationToken token)
		{
		try
			{
			bool windows = RuntimeInformation.IsOSPlatform (OSPlatform.Windows);
			if (!windows && !File.Exists ("/proc/net/arp"))
				return Array.Empty<IPAddress> ();
			var network = NetworkInterface.GetAllNetworkInterfaces ()
				.Where (nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
				.SelectMany (nic => nic.GetIPProperties ().UnicastAddresses)
				.Where (entry => entry.Address.AddressFamily == AddressFamily.InterNetwork && entry.IPv4Mask != null)
				.Select (entry => (Local: entry.Address, Mask: Number (entry.IPv4Mask)))
				.Where (entry => (Number (entry.Local) & entry.Mask) == (Number (seed) & entry.Mask))
				.OrderByDescending (entry => entry.Mask)
				.FirstOrDefault ();
			if (network.Local == null)
				return Array.Empty<IPAddress> ();
			var candidates = new HashSet<IPAddress> ();
			uint subnet = Number (network.Local) & network.Mask;
			void Collect ()
				{
				var matches = windows ? FromWindows (mac) : FromLinux (File.ReadLines ("/proc/net/arp"), mac);
				candidates.UnionWith (matches.Where (ip => (Number (ip) & network.Mask) == subnet &&
					!ip.Equals (seed) && !ip.Equals (network.Local)));
				}

			Collect ();
			// Keep an active lookup to one /24 on a large network. Cached matches can come from the whole local subnet.
			using var udp = new UdpClient (new IPEndPoint (network.Local, 0));
			var targets = ProbeTargets (network.Local, network.Mask, seed);
			byte[] empty = Array.Empty<byte> ();
			for (int i = 0; i < targets.Count; i++)
				{
				token.ThrowIfCancellationRequested ();
				try
					{
					await udp.SendAsync (empty, 0, new IPEndPoint (targets[i], port)).ConfigureAwait (false);
					}
				catch (SocketException) { }
				if (i % 16 == 15)
					{
					await Task.Delay (45, token).ConfigureAwait (false);
					Collect ();
					}
				}
			await Task.Delay (250, token).ConfigureAwait (false);
			Collect ();
			return candidates.ToArray ();
			}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or NetworkInformationException or
			SocketException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
			{
			return Array.Empty<IPAddress> ();
			}
		}

	internal static IReadOnlyList<IPAddress> ProbeTargets (IPAddress local, uint mask, IPAddress seed)
		{
		uint localAddress = Number (local), previous = Number (seed);
		uint first = localAddress & mask, last = first | ~mask;
		if ((previous & mask) != first || last - first < 3)
			return Array.Empty<IPAddress> ();
		uint start = Math.Max (first + 1, previous & 0xffffff00u);
		uint end = Math.Min (last - 1, previous | 0xffu);
		var targets = new List<IPAddress> ();
		for (uint value = start; value <= end; value++)
			if (value != previous && value != localAddress)
				targets.Add (IpAddress (value));
		return targets;
		}

	internal static IEnumerable<IPAddress> FromLinux (IEnumerable<string> lines, byte[] mac)
		{
		foreach (string line in lines)
			{
			var fields = line.Split ((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
			if (fields.Length >= 6 && fields[2].StartsWith ("0x", StringComparison.OrdinalIgnoreCase) &&
				int.TryParse (fields[2].Substring (2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int flags) && (flags & 2) != 0 &&
				TvProtocol.TryMac (fields[3], out var found) && found.SequenceEqual (mac) &&
				IPAddress.TryParse (fields[0], out var address) && address.AddressFamily == AddressFamily.InterNetwork)
				yield return address;
			}
		}

	private static IReadOnlyList<IPAddress> FromWindows (byte[] mac)
		{
		uint size = 0;
		const uint insufficientBuffer = 122;
		if (GetIpNetTable (IntPtr.Zero, ref size, false) != insufficientBuffer || size < 4 || size > 1024 * 1024)
			return Array.Empty<IPAddress> ();
		IntPtr table = Marshal.AllocHGlobal ((int)size);
		try
			{
			if (GetIpNetTable (table, ref size, false) != 0)
				return Array.Empty<IPAddress> ();
			const int rowSize = 24;
			int count = Math.Min (Marshal.ReadInt32 (table), ((int)size - 4) / rowSize);
			var matches = new List<IPAddress> ();
			byte[] found = new byte[6];
			byte[] address = new byte[4];
			for (int i = 0; i < count; i++)
				{
				IntPtr row = IntPtr.Add (table, 4 + rowSize * i);
				if (Marshal.ReadInt32 (row, 4) != found.Length || Marshal.ReadInt32 (row, 20) is not (3 or 4))
					continue;
				Marshal.Copy (IntPtr.Add (row, 8), found, 0, found.Length);
				if (!found.SequenceEqual (mac))
					continue;
				Marshal.Copy (IntPtr.Add (row, 16), address, 0, address.Length);
				matches.Add (new IPAddress (address));
				}
			return matches;
			}
		finally { Marshal.FreeHGlobal (table); }
		}

	[DllImport ("iphlpapi.dll", ExactSpelling = true)]
	private static extern uint GetIpNetTable (IntPtr table, ref uint size, [MarshalAs (UnmanagedType.Bool)] bool order);

	private static uint Number (IPAddress address)
		{
		byte[] bytes = address.GetAddressBytes ();
		return (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8 | bytes[3];
		}

	private static IPAddress IpAddress (uint value) => new (new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });
	}