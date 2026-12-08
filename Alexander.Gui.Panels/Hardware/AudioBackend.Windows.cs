using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Gui.Panels.Hardware;

// Windows: the Core Audio endpoints (what the Sound dialog lists), through a PowerShell script that compiles a
// small helper once (Add-Type, into %LOCALAPPDATA%\Alexander\audio\audio-<hash>.dll - the compile is the first
// call's two or three seconds; after that a call is one PowerShell start). Nothing to install, no admin rights
// - except for "Enabled", which Windows only lets an administrator change.
//
//   audio-<hash>.ps1 -Action list -Kind playback|recording            -> [{Id, Name, Description, State, ...}]
//   audio-<hash>.ps1 -Action set  -Kind ... -Id <endpoint> -Setting volume|mute|default|defaultComm|enabled -Value <v>
//                                                                      -> {"ok":true} or {"ok":false,"error":"..."}
//
// The script's text is in this file; its name holds a hash of it, so a changed script is written (and compiled)
// again and the older ones are removed.
internal sealed class WindowsAudio : IAudioBackend {
	public string Name => "Windows (Core Audio, through PowerShell)";

	private static readonly SemaphoreSlim Gate = new(1, 1);
	private static string? scriptPath;

	private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Alexander", "audio");

	public async Task<IReadOnlyList<AudioDevice>> ListAsync(AudioKind kind, CancellationToken cancellationToken) {
		var result = await RunAsync(["-Action", "list", "-Kind", KindName(kind)], cancellationToken);

		return ParseDevices(result.Output, result.Ok ? null : result.Reason);
	}

	public async Task SetAsync(AudioKind kind, string deviceId, string key, string value, CancellationToken cancellationToken) {
		var result = await RunAsync(["-Action", "set", "-Kind", KindName(kind), "-Id", deviceId, "-Setting", key, "-Value", value], cancellationToken);

		Check(result.Output, result.Ok ? null : result.Reason);
	}

	private static string KindName(AudioKind kind) => kind == AudioKind.Recording ? "recording" : "playback";

	// --- reading what the script printed ------------------------------------------------------------------

	private static JsonNode Parse(string output, string? failure) {
		var text = output.Trim();

		if (text.Length == 0) {
			throw new InvalidOperationException(failure is null ? "Windows' audio helper printed nothing." : $"Windows' audio helper failed: {failure}");
		}

		try {
			return JsonNode.Parse(text) ?? throw new InvalidOperationException("Windows' audio helper printed nothing.");
		}
		catch (System.Text.Json.JsonException) {
			throw new InvalidOperationException($"Windows' audio helper printed something unexpected: {text[..Math.Min(text.Length, 160)]}");
		}
	}

	private static void Check(string output, string? failure) {
		if (Parse(output, failure) is JsonObject answer && answer["ok"]?.GetValue<bool>() == true) {
			return;
		}

		throw new InvalidOperationException(Clean(Parse(output, failure)["error"]?.GetValue<string>() ?? "Windows refused."));
	}

	// PowerShell wraps a .NET exception's message: Exception calling "Set" with "4" argument(s): "Volume is 0 to 100."
	private static string Clean(string message) {
		var wrapped = Regex.Match(message, "^Exception calling \"[^\"]*\" with \"[^\"]*\" argument\\(s\\): \"(?<text>.*)\"\\s*$", RegexOptions.Singleline);

		return wrapped.Success ? wrapped.Groups["text"].Value : message;
	}

	// The devices as the script printed them (public so the parsing can be tried without running PowerShell).
	public static List<AudioDevice> ParseDevices(string output, string? failure = null) {
		var node = Parse(output, failure);

		if (node is JsonObject { } error) {
			throw new InvalidOperationException(Clean(error["error"]?.GetValue<string>() ?? "Windows audio helper failed."));
		}

		var devices = new List<AudioDevice>();

		foreach (var item in node as JsonArray ?? new JsonArray()) {
			if (item is not JsonObject device) {
				continue;
			}

			var state = Whole(device["State"]);

			// 4: a device Windows remembers that isn't there at all (the Sound dialog doesn't list these either).
			if (state == 4) {
				continue;
			}

			var id = Text(device["Id"]);
			var active = state == 1;
			var values = new List<AudioValue>();

			if (Whole(device["Volume"]) is >= 0 and var volume) {
				values.Add(new AudioValue(AudioKeys.Volume, "Volume", volume.ToString(), AudioType.Percent, Writable: active));
			}

			if (Whole(device["Mute"]) is >= 0 and var mute) {
				values.Add(new AudioValue(AudioKeys.Mute, "Mute", mute == 1 ? "true" : "false", AudioType.Toggle, Writable: active));
			}

			values.Add(new AudioValue(AudioKeys.Default, "Default device", Flag(device["IsDefault"]), AudioType.Toggle, Writable: active, Note: "Windows plays (or records) with the default device unless a program picks another."));
			values.Add(new AudioValue(AudioKeys.DefaultComm, "Default communications device", Flag(device["IsDefaultComm"]), AudioType.Toggle, Writable: active, Note: "The device calls and meetings use."));
			values.Add(new AudioValue(AudioKeys.Enabled, "Enabled", state == 2 ? "false" : "true", AudioType.Toggle, Writable: state is 1 or 2, Note: "Turning a device off or on needs administrator rights."));

			if (Whole(device["Rate"]) is > 0 and var rate) {
				values.Add(new AudioValue(AudioKeys.Rate, "Sample rate", rate.ToString(), AudioType.Text, Writable: false, Unit: "Hz", Note: "Windows' own format for the device (Properties > Advanced). Not changed from here."));
			}

			if (Whole(device["Bits"]) is > 0 and var bits) {
				values.Add(new AudioValue(AudioKeys.Bits, "Bit depth", bits.ToString(), AudioType.Text, Writable: false, Unit: "bit"));
			}

			if (Whole(device["Channels"]) is > 0 and var channels) {
				values.Add(new AudioValue(AudioKeys.Channels, "Channels", channels.ToString(), AudioType.Text, Writable: false));
			}

			var status = state switch {
				1 => "Ready",
				2 => "Disabled",
				8 => "Not plugged in",
				_ => "Unavailable"
			};

			devices.Add(new AudioDevice(id, Text(device["Name"]), Text(device["Description"]), status, values));
		}

		return devices;
	}

	private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

	private static int Whole(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : -1;

	private static string Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var on) && on ? "true" : "false";

	// --- running the script ---------------------------------------------------------------------------------

	private static async Task<AudioProcess.Result> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken) {
		await Gate.WaitAsync(cancellationToken);

		try {
			var path = await Task.Run(EnsureScript, cancellationToken);
			var all = new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path };
			all.AddRange(arguments);

			// The first call compiles the helper: a minute is plenty, and no more.
			return await AudioProcess.RunAsync("powershell.exe", all, TimeSpan.FromSeconds(60), cancellationToken);
		}
		finally {
			Gate.Release();
		}
	}

	private static string EnsureScript() {
		if (scriptPath is not null && File.Exists(scriptPath)) {
			return scriptPath;
		}

		var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Script)))[..10].ToLowerInvariant();
		var name = $"audio-{hash}";
		var path = Path.Combine(Folder, name + ".ps1");

		Directory.CreateDirectory(Folder);

		if (!File.Exists(path)) {
			// With a byte order mark, so Windows PowerShell 5.1 reads it as UTF-8.
			File.WriteAllText(path, Script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
		}

		// The helpers of older versions of the script.
		foreach (var old in Directory.EnumerateFiles(Folder, "audio-*")) {
			if (!Path.GetFileNameWithoutExtension(old).Equals(name, StringComparison.OrdinalIgnoreCase)) {
				try {
					File.Delete(old);
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
					// In use: the next time.
				}
			}
		}

		return scriptPath = path;
	}

	// The script. Its C# is the helper (C# 5: what Add-Type's compiler takes).
	private const string Script = """"
param(
	[string]$Action = 'list',
	[string]$Kind = 'playback',
	[string]$Id = '',
	[string]$Setting = '',
	[string]$Value = ''
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

$source = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public sealed class AlexDevice {
	public string Id;
	public string Name;
	public string Description;
	public string FullName;
	public int State;
	public bool IsDefault;
	public bool IsDefaultComm;
	public int Volume = -1;
	public int Mute = -1;
	public int Channels;
	public int Bits;
	public int Rate;
}

public static class AlexAudio {
	[StructLayout(LayoutKind.Sequential)]
	struct PropertyKey { public Guid fmtid; public int pid; }

	[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IMMDeviceEnumerator {
		[PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
		[PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
		[PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
		[PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
		[PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
	}

	[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IMMDeviceCollection {
		[PreserveSig] int GetCount(out int count);
		[PreserveSig] int Item(int index, out IMMDevice device);
	}

	[Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IMMDevice {
		[PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
		[PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
		[PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
		[PreserveSig] int GetState(out int state);
	}

	[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IPropertyStore {
		[PreserveSig] int GetCount(out int count);
		[PreserveSig] int GetAt(int index, out PropertyKey key);
		[PreserveSig] int GetValue(ref PropertyKey key, IntPtr value);
	}

	[Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IAudioEndpointVolume {
		[PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
		[PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
		[PreserveSig] int GetChannelCount(out int count);
		[PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
		[PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
		[PreserveSig] int GetMasterVolumeLevel(out float level);
		[PreserveSig] int GetMasterVolumeLevelScalar(out float level);
		[PreserveSig] int SetChannelVolumeLevel(int channel, float level, ref Guid context);
		[PreserveSig] int SetChannelVolumeLevelScalar(int channel, float level, ref Guid context);
		[PreserveSig] int GetChannelVolumeLevel(int channel, out float level);
		[PreserveSig] int GetChannelVolumeLevelScalar(int channel, out float level);
		[PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
		[PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
	}

	[Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IPolicyConfig {
		[PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr format);
		[PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int isDefault, IntPtr format);
		[PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
		[PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
		[PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int isDefault, IntPtr defaultPeriod, IntPtr minimumPeriod);
		[PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr period);
		[PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
		[PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
		[PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int bFx, ref PropertyKey key, IntPtr value);
		[PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int bFx, ref PropertyKey key, IntPtr value);
		[PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
		[PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
	}

	[DllImport("ole32.dll")]
	static extern int PropVariantClear(IntPtr value);

	static readonly Guid VolumeId = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

	static IMMDeviceEnumerator Enumerator() {
		return (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
	}

	static void Check(int result, string what) {
		if (result != 0) {
			throw new InvalidOperationException(what + " failed (0x" + result.ToString("X8") + ").");
		}
	}

	static string DefaultId(IMMDeviceEnumerator enumerator, int flow, int role) {
		IMMDevice device;
		string id;

		if (enumerator.GetDefaultAudioEndpoint(flow, role, out device) != 0 || device == null) {
			return "";
		}

		device.GetId(out id);
		return id ?? "";
	}

	static string Text(IPropertyStore store, Guid format, int pid) {
		PropertyKey key = new PropertyKey { fmtid = format, pid = pid };
		IntPtr value = Marshal.AllocCoTaskMem(24);

		try {
			for (int index = 0; index < 24; index++) {
				Marshal.WriteByte(value, index, 0);
			}

			if (store.GetValue(ref key, value) != 0) {
				return "";
			}

			string text = "";

			if (Marshal.ReadInt16(value) == 31) {
				text = Marshal.PtrToStringUni(Marshal.ReadIntPtr(value, 8)) ?? "";
			}

			PropVariantClear(value);
			return text;
		}
		finally {
			Marshal.FreeCoTaskMem(value);
		}
	}

	// The device's own format (channels, bit depth, rate), as Windows shows it under Advanced.
	static void FormatOf(IPropertyStore store, AlexDevice item) {
		PropertyKey key = new PropertyKey { fmtid = new Guid("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), pid = 0 };
		IntPtr value = Marshal.AllocCoTaskMem(24);

		try {
			for (int index = 0; index < 24; index++) {
				Marshal.WriteByte(value, index, 0);
			}

			if (store.GetValue(ref key, value) != 0) {
				return;
			}

			if (Marshal.ReadInt16(value) == 65) {
				int size = Marshal.ReadInt32(value, 8);
				IntPtr data = Marshal.ReadIntPtr(value, 8 + IntPtr.Size);

				if (size >= 16 && data != IntPtr.Zero) {
					item.Channels = Marshal.ReadInt16(data, 2);
					item.Rate = Marshal.ReadInt32(data, 4);
					item.Bits = Marshal.ReadInt16(data, 14);
				}
			}

			PropVariantClear(value);
		}
		finally {
			Marshal.FreeCoTaskMem(value);
		}
	}

	public static List<AlexDevice> Devices(int flow) {
		List<AlexDevice> list = new List<AlexDevice>();
		IMMDeviceEnumerator enumerator = Enumerator();
		string defaultId = DefaultId(enumerator, flow, 0);
		string commId = DefaultId(enumerator, flow, 2);
		IMMDeviceCollection collection;
		int count;

		Check(enumerator.EnumAudioEndpoints(flow, 0xF, out collection), "Listing the devices");
		collection.GetCount(out count);

		for (int index = 0; index < count; index++) {
			IMMDevice device;
			collection.Item(index, out device);

			AlexDevice item = new AlexDevice();
			device.GetId(out item.Id);
			device.GetState(out item.State);
			item.IsDefault = item.Id == defaultId;
			item.IsDefaultComm = item.Id == commId;

			IPropertyStore store;

			if (device.OpenPropertyStore(0, out store) == 0) {
				Guid shell = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");
				item.Name = Text(store, shell, 2);
				item.Description = Text(store, new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);
				item.FullName = Text(store, shell, 14);
				FormatOf(store, item);
			}

			if (item.State == 1) {
				try {
					object volume;
					Guid iid = VolumeId;

					if (device.Activate(ref iid, 23, IntPtr.Zero, out volume) == 0) {
						IAudioEndpointVolume endpoint = (IAudioEndpointVolume)volume;
						float level;
						bool muted;

						if (endpoint.GetMasterVolumeLevelScalar(out level) == 0) {
							item.Volume = (int)Math.Round(level * 100);
						}

						if (endpoint.GetMute(out muted) == 0) {
							item.Mute = muted ? 1 : 0;
						}
					}
				}
				catch (COMException) {
					// A device that won't say: its values stay unknown.
				}
			}

			list.Add(item);
		}

		return list;
	}

	static IAudioEndpointVolume VolumeOf(int flow, string id) {
		IMMDevice device;
		object volume;
		Guid iid = VolumeId;

		Check(Enumerator().GetDevice(id, out device), "Finding the device");

		if (device.Activate(ref iid, 23, IntPtr.Zero, out volume) != 0) {
			throw new InvalidOperationException("This device has no volume to change (is it plugged in and enabled?).");
		}

		return (IAudioEndpointVolume)volume;
	}

	public static void Set(int flow, string id, string setting, string value) {
		Guid context = Guid.Empty;
		bool on = value == "true" || value == "1" || value == "on" || value == "yes";

		if (setting == "volume") {
			int percent = int.Parse(value);

			if (percent < 0 || percent > 100) {
				throw new InvalidOperationException("Volume is 0 to 100.");
			}

			Check(VolumeOf(flow, id).SetMasterVolumeLevelScalar(percent / 100f, ref context), "Setting the volume");
		} else if (setting == "mute") {
			Check(VolumeOf(flow, id).SetMute(on, ref context), "Setting mute");
		} else if (setting == "default" || setting == "defaultComm") {
			if (!on) {
				throw new InvalidOperationException("A default can't be switched off: make another device the default instead.");
			}

			IPolicyConfig policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")));

			if (setting == "default") {
				Check(policy.SetDefaultEndpoint(id, 0), "Setting the default device");
				Check(policy.SetDefaultEndpoint(id, 1), "Setting the default device");
			} else {
				Check(policy.SetDefaultEndpoint(id, 2), "Setting the default communications device");
			}
		} else if (setting == "enabled") {
			IPolicyConfig policy = (IPolicyConfig)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")));
			Check(policy.SetEndpointVisibility(id, on ? 1 : 0), on ? "Enabling the device" : "Disabling the device (this usually needs administrator rights)");
		} else {
			throw new InvalidOperationException("'" + setting + "' can't be changed here.");
		}
	}
}
'@

if (-not ('AlexAudio' -as [type])) {
	$dll = Join-Path $PSScriptRoot ([IO.Path]::GetFileNameWithoutExtension($PSCommandPath) + '.dll')

	if (-not (Test-Path $dll)) {
		Add-Type -TypeDefinition $source -OutputAssembly $dll
	}

	Add-Type -Path $dll
}

try {
	$flow = if ($Kind -eq 'recording') { 1 } else { 0 }

	if ($Action -eq 'list') {
		[Console]::Out.Write((ConvertTo-Json -InputObject @([AlexAudio]::Devices($flow)) -Compress -Depth 3))
	}
	elseif ($Action -eq 'set') {
		[AlexAudio]::Set($flow, $Id, $Setting, $Value)
		[Console]::Out.Write('{"ok":true}')
	}
	else {
		throw "Unknown action '$Action'."
	}
}
catch {
	$message = $_.Exception.Message
	[Console]::Out.Write((ConvertTo-Json -InputObject @{ ok = $false; error = $message } -Compress))
	exit 1
}
"""";
}
