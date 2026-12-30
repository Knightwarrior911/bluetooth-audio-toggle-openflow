using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

// Shared native Windows Core Audio / KS + targeted Bluetooth ACL disconnect control
// supporting multiple paired Bluetooth audio devices (Ray-Ban Meta + AirPods Pro).
// No network access, pairing, service disable, or driver changes.

namespace RayBanAudio {

  [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IMMDeviceEnumerator {
    void EnumAudioEndpoints(int flow, uint mask, out IMMDeviceCollection c);
    void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice d);
    void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice d);
    void RegisterEndpointNotificationCallback(IMMNotificationClient client);
    void UnregisterEndpointNotificationCallback(IMMNotificationClient client);
  }

  [ComImport, Guid("7991eec9-7e89-4d85-8390-6c703cec60c0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IMMNotificationClient {
    void OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, uint newState);
    void OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
    void OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
    void OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string defaultDeviceId);
    void OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string deviceId, PropertyKey key);
  }

  [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IMMDeviceCollection {
    void GetCount(out uint n);
    void Item(uint i, out IMMDevice d);
  }

  [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IMMDevice {
    void Activate(ref Guid iid, uint ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    void OpenPropertyStore(uint access, out IPropertyStore p);
    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    void GetState(out uint state);
  }

  [StructLayout(LayoutKind.Sequential)]
  struct PropertyKey {
    public Guid fmt;
    public uint pid;
    public PropertyKey(string g, uint p) { fmt = new Guid(g); pid = p; }
  }

  [StructLayout(LayoutKind.Sequential)]
  struct PropVariant {
    public ushort vt, r1, r2, r3;
    public IntPtr value, value2;
  }

  [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IPropertyStore {
    void GetCount(out uint n);
    void GetAt(uint i, out PropertyKey k);
    void GetValue(ref PropertyKey k, out PropVariant v);
  }

  [ComImport, Guid("2a07407e-6497-4a18-9787-32f79bd0d98f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IDeviceTopology {
    void GetConnectorCount(out uint n);
    void GetConnector(uint i, out IConnector c);
  }

  [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IConnector {
    void GetConnectorType(out int t);
    void GetDataFlow(out int f);
    void ConnectTo(IConnector c);
    void Disconnect();
    void IsConnected([MarshalAs(UnmanagedType.Bool)] out bool b);
    void GetConnectedTo(out IConnector c);
    void GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    void GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
  }

  [StructLayout(LayoutKind.Sequential)]
  struct KsPropertyData {
    public Guid set;
    public uint id, flags;
  }

  [ComImport, Guid("28f54685-06fd-11d2-b27a-00a0c9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IKsControl {
    [PreserveSig] int KsProperty(ref KsPropertyData k, uint n, IntPtr d, uint size, out uint ret);
  }

  public enum DeviceKind {
    Glasses,
    Earbuds
  }

  public sealed class AudioDeviceProfile {
    public string Key;          // e.g. "rayban", "airpods"
    public string DisplayName;  // e.g. "Ray-Ban", "AirPods"
    public string ModelLabel;   // e.g. "RB Meta", "AirPods Pro"
    public string MatchPattern; // Exact/substring match in Windows audio endpoint name/friendly
    public string ShortcutText; // e.g. "Win+F2", "Win+F3"
    public string MutexName;    // Per-device switch mutex
    public DeviceKind Kind;
  }

  public enum RayBanState {
    NotFound,
    Released,
    Partial,
    Connected
  }

  public sealed class AudioEndpoint {
    public string Id;
    public string Name;
    public string Friendly;
    public string Container;
    public string Filter;
    public uint State;
    public int Flow; // 0 = Render (Output), 1 = Capture (Input)
    internal IMMDevice Device;

    public bool IsActive { get { return State == 1; } }
    public bool IsHfp { get { return Filter != null && Filter.IndexOf("bthhfenum", StringComparison.OrdinalIgnoreCase) >= 0; } }
    public bool IsA2dp { get { return Filter != null && Filter.IndexOf("bthenum", StringComparison.OrdinalIgnoreCase) >= 0; } }
  }

  public sealed class AudioSnapshot {
    public AudioDeviceProfile Profile;
    public RayBanState State;
    public bool HeadphonesActive;
    public bool MicActive;
    public bool HasOutputEndpoint;
    public bool HasInputEndpoint;
    public List<AudioEndpoint> Endpoints = new List<AudioEndpoint>();
    public string Error;

    public string StateKey {
      get {
        return State.ToString() + ":" + (HeadphonesActive ? "1" : "0") + ":" + (MicActive ? "1" : "0");
      }
    }
  }

  public sealed class SwitchResult {
    public AudioDeviceProfile Profile;
    public bool Success;
    public bool Busy;
    public bool TargetConnect;
    public long ElapsedMs;
    public int Retries;
    public AudioSnapshot Snapshot;
    public string Headline;
    public string ShortReason;
    public string LogText;
  }

  sealed class SwitchNotifyClient : IMMNotificationClient {
    readonly HashSet<string> _ids;
    readonly AutoResetEvent _signal;

    public SwitchNotifyClient(IEnumerable<string> endpointIds, AutoResetEvent signal) {
      _ids = new HashSet<string>(endpointIds, StringComparer.OrdinalIgnoreCase);
      _signal = signal;
    }

    public void OnDeviceStateChanged(string deviceId, uint newState) {
      if (deviceId != null && _ids.Contains(deviceId)) _signal.Set();
    }
    public void OnDeviceAdded(string deviceId) { _signal.Set(); }
    public void OnDeviceRemoved(string deviceId) { _signal.Set(); }
    public void OnDefaultDeviceChanged(int flow, int role, string defaultDeviceId) { }
    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
  }

  public sealed class ExternalStateWatcher : IDisposable {
    sealed class Client : IMMNotificationClient {
      readonly Action _onChange;
      public Client(Action onChange) { _onChange = onChange; }
      public void OnDeviceStateChanged(string deviceId, uint newState) { _onChange(); }
      public void OnDeviceAdded(string deviceId) { _onChange(); }
      public void OnDeviceRemoved(string deviceId) { _onChange(); }
      public void OnDefaultDeviceChanged(int flow, int role, string defaultDeviceId) { }
      public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
    }

    IMMDeviceEnumerator _enum;
    Client _client;
    bool _disposed;

    public ExternalStateWatcher(Action onAudioTopologyChanged) {
      _enum = RayBanCore.CreateEnumerator();
      _client = new Client(onAudioTopologyChanged);
      _enum.RegisterEndpointNotificationCallback(_client);
    }

    public void Dispose() {
      if (_disposed) return;
      _disposed = true;
      try {
        if (_enum != null && _client != null)
          _enum.UnregisterEndpointNotificationCallback(_client);
      } catch { }
      _client = null;
      _enum = null;
    }
  }

  public static class RayBanCore {
    public static readonly AudioDeviceProfile RayBanProfile = new AudioDeviceProfile {
      Key = "rayban",
      DisplayName = "Ray-Ban",
      ModelLabel = "RB Meta",
      MatchPattern = Environment.GetEnvironmentVariable("RAYBAN_AUDIO_MATCH") ?? "RB Meta",
      ShortcutText = "Win+F2",
      MutexName = "Local\\RayBanAudioToggle",
      Kind = DeviceKind.Glasses
    };

    public static readonly AudioDeviceProfile AirPodsProfile = new AudioDeviceProfile {
      Key = "airpods",
      DisplayName = "AirPods",
      ModelLabel = "AirPods Pro",
      MatchPattern = Environment.GetEnvironmentVariable("AIRPODS_AUDIO_MATCH") ?? "AirPods Pro",
      ShortcutText = "Win+F3",
      MutexName = "Local\\AirPodsAudioTogglePro",
      Kind = DeviceKind.Earbuds
    };

    public static readonly AudioDeviceProfile[] AllProfiles = new[] { RayBanProfile, AirPodsProfile };

    public static AudioDeviceProfile ResolveProfile(string key) {
      if (string.IsNullOrEmpty(key)) return RayBanProfile;
      string k = key.Trim().ToLowerInvariant();
      if (k == "airpods" || k == "airpodspro" || k == "pods") return AirPodsProfile;
      if (k == "rayban" || k == "rb" || k == "meta" || k == "glasses") return RayBanProfile;
      throw new Exception("Unknown device: " + key + ". Use 'rayban' or 'airpods'.");
    }

    public static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "last-run.txt");

    const int DisconnectHfpWaitMs = 3500;
    const int DisconnectSettleAfterHfpMs = 300;
    const int DisconnectVerifyWaitMs = 3500;
    const int DisconnectRetryWaitMs = 5500;

    const int ConnectStaggerMs = 50;
    const int ConnectVerifyWaitMs = 4500;
    const int ConnectRetryWaitMs = 6000;
    const int EventPollStepMs = 25;

    static readonly Guid ClsidMMDeviceEnumerator = new Guid("bcde0395-e52f-467c-8e3d-c4579291692e");
    static readonly Guid IidDeviceTopology = new Guid("2a07407e-6497-4a18-9787-32f79bd0d98f");
    static readonly Guid IidKsControl = new Guid("28f54685-06fd-11d2-b27a-00a0c9223196");
    static readonly Guid KsPropSetBtAudio = new Guid("7fa06c40-b8f6-4c7e-8556-e8c33a12e54d");

    [StructLayout(LayoutKind.Sequential)]
    struct BLUETOOTH_FIND_RADIO_PARAMS { public uint dwSize; }

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant v);
    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pParams, out IntPtr phRadio);
    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern bool BluetoothFindNextRadio(IntPtr hFind, out IntPtr phRadio);
    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    static extern bool BluetoothFindRadioClose(IntPtr hFind);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, ref ulong lpInBuffer, uint nInBufferSize,
      IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    const uint IOCTL_BTH_DISCONNECT_DEVICE = 0x0041000C;

    static bool TryExtractTargetMac(List<AudioEndpoint> ends, out ulong mac) {
      mac = 0;
      foreach (var ep in ends) {
        if (string.IsNullOrEmpty(ep.Filter)) continue;
        var m = Regex.Match(ep.Filter, @"&([0-9a-fA-F]{12})(?:_|#|$)");
        if (m.Success) {
          ulong parsed = Convert.ToUInt64(m.Groups[1].Value, 16);
          if (parsed != 0) { mac = parsed; return true; }
        }
      }
      return false;
    }

    static bool TryDisconnectBluetoothAcl(ulong mac, List<string> diag) {
      var timer = Stopwatch.StartNew();
      try {
        var p = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_FIND_RADIO_PARAMS)) };
        IntPtr hRadio;
        IntPtr hFind = BluetoothFindFirstRadio(ref p, out hRadio);
        if (hFind == IntPtr.Zero) {
          diag.Add(string.Format("BTH_ACL no-radio err={0} ({1} ms)", Marshal.GetLastWin32Error(), timer.ElapsedMilliseconds));
          return false;
        }
        try {
          bool anyOk = false;
          int lastErr = 0;
          do {
            try {
              uint ret;
              if (DeviceIoControl(hRadio, IOCTL_BTH_DISCONNECT_DEVICE, ref mac, 8, IntPtr.Zero, 0, out ret, IntPtr.Zero)) {
                anyOk = true;
              } else {
                lastErr = Marshal.GetLastWin32Error();
              }
            } finally {
              CloseHandle(hRadio);
            }
          } while (BluetoothFindNextRadio(hFind, out hRadio));
          timer.Stop();
          diag.Add(string.Format("BTH_ACL ok={0} err={1} ({2} ms) mac=0x{3:X12}", anyOk, lastErr, timer.ElapsedMilliseconds, mac));
          return anyOk;
        } finally {
          BluetoothFindRadioClose(hFind);
        }
      } catch (Exception ex) {
        timer.Stop();
        diag.Add(string.Format("BTH_ACL ex ({0} ms): {1}", timer.ElapsedMilliseconds, ex.Message));
        return false;
      }
    }

    internal static IMMDeviceEnumerator CreateEnumerator() {
      return (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator));
    }

    static string ReadProp(IPropertyStore p, PropertyKey k) {
      PropVariant v;
      try { p.GetValue(ref k, out v); } catch (COMException) { return ""; }
      try {
        if (v.vt == 31) return Marshal.PtrToStringUni(v.value) ?? "";
        if (v.vt == 72 && v.value != IntPtr.Zero) return Marshal.PtrToStructure(v.value, typeof(Guid)).ToString();
        return "";
      } finally {
        PropVariantClear(ref v);
      }
    }

    public static List<AudioEndpoint> EnumerateAll(bool includeAllFilters = true) { return EnumerateAll(null, includeAllFilters); }

    internal static List<AudioEndpoint> EnumerateAll(IMMDeviceEnumerator en, bool includeAllFilters = true) {
      var list = new List<AudioEndpoint>();
      if (en == null) en = CreateEnumerator();
      for (int flow = 0; flow < 2; flow++) {
        IMMDeviceCollection c;
        en.EnumAudioEndpoints(flow, 9, out c); // ACTIVE (1) | UNPLUGGED (8)
        uint n;
        c.GetCount(out n);
        for (uint i = 0; i < n; i++) {
          IMMDevice d;
          c.Item(i, out d);
          string id;
          d.GetId(out id);
          uint state;
          d.GetState(out state);
          IPropertyStore p;
          d.OpenPropertyStore(0, out p);
          var name = ReadProp(p, new PropertyKey("026e516e-b814-414b-83cd-856d6fef4822", 2));
          var friendly = ReadProp(p, new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 14));
          var container = ReadProp(p, new PropertyKey("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c", 2));
          var ep = new AudioEndpoint {
            Id = id,
            Name = name,
            Friendly = friendly,
            Container = container,
            Filter = "",
            State = state,
            Flow = flow,
            Device = d
          };
          if (includeAllFilters) {
            ep.Filter = ReadFilterId(d);
          }
          list.Add(ep);
        }
      }
      return list;
    }

    static string ReadFilterId(IMMDevice d) {
      try {
        object o;
        Guid t = IidDeviceTopology;
        d.Activate(ref t, 23, IntPtr.Zero, out o);
        var topo = o as IDeviceTopology;
        if (topo == null) return "";
        IConnector con;
        topo.GetConnector(0, out con);
        string filter;
        con.GetDeviceIdConnectedTo(out filter);
        return filter ?? "";
      } catch (Exception) {
        return "";
      }
    }

    static bool MatchesProfile(AudioEndpoint a, AudioDeviceProfile profile) {
      string target = profile.MatchPattern;
      if (string.IsNullOrEmpty(target)) return false;
      return (a.Name != null && a.Name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0)
        || (a.Friendly != null && a.Friendly.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    public static List<AudioEndpoint> FindTargetEndpoints(AudioDeviceProfile profile = null) {
      return FindTargetEndpoints(null, profile ?? RayBanProfile);
    }

    internal static List<AudioEndpoint> FindTargetEndpoints(IMMDeviceEnumerator en, AudioDeviceProfile profile) {
      if (profile == null) profile = RayBanProfile;
      var all = EnumerateAll(en, false);
      var exact = all.Where(a => MatchesProfile(a, profile)).ToList();
      if (exact.Count == 0)
        throw new Exception("No audio endpoints found for " + profile.ModelLabel + ". Check that it is paired in Windows.");
      var ids = exact.Select(x => x.Container)
        .Where(x => !string.IsNullOrEmpty(x) && x != "00000000-0000-0000-0000-000000000000")
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
      if (ids.Count > 1)
        throw new Exception("Multiple matching device containers found for " + profile.ModelLabel + ". No changes made.");
      var matched = all.Where(a => MatchesProfile(a, profile) || (ids.Count == 1 && string.Equals(a.Container, ids[0], StringComparison.OrdinalIgnoreCase))).ToList();
      foreach (var ep in matched) {
        if (string.IsNullOrEmpty(ep.Filter)) ep.Filter = ReadFilterId(ep.Device);
      }
      return matched;
    }

    public static AudioSnapshot GetSnapshot(AudioDeviceProfile profile = null) {
      return GetSnapshot(null, profile ?? RayBanProfile);
    }

    internal static AudioSnapshot GetSnapshot(IMMDeviceEnumerator en, AudioDeviceProfile profile) {
      if (profile == null) profile = RayBanProfile;
      try {
        var ends = FindTargetEndpoints(en, profile);
        return BuildSnapshot(profile, ends);
      } catch (Exception ex) {
        return new AudioSnapshot { Profile = profile, State = RayBanState.NotFound, Error = ex.Message };
      }
    }

    static bool HasStereoA2dpOutput(List<AudioEndpoint> ends) {
      return ends.Any(a => a.Flow == 0 && a.IsA2dp);
    }

    static AudioSnapshot BuildSnapshot(AudioDeviceProfile profile, List<AudioEndpoint> ends) {
      bool hasOut = ends.Any(a => a.Flow == 0);
      bool hasIn = ends.Any(a => a.Flow == 1);
      bool hasA2dp = HasStereoA2dpOutput(ends);
      bool headphonesActive = hasA2dp
        ? ends.Any(a => a.Flow == 0 && a.IsA2dp && a.State == 1)
        : ends.Any(a => a.Flow == 0 && a.State == 1);
      bool micActive = ends.Any(a => a.Flow == 1 && a.State == 1);
      bool anyActive = ends.Any(a => a.State == 1);

      RayBanState st;
      if (headphonesActive && micActive) st = RayBanState.Connected;
      else if (!anyActive) st = RayBanState.Released;
      else st = RayBanState.Partial;

      return new AudioSnapshot {
        Profile = profile,
        State = st,
        HeadphonesActive = headphonesActive,
        MicActive = micActive,
        HasOutputEndpoint = hasOut,
        HasInputEndpoint = hasIn,
        Endpoints = ends
      };
    }

    static void RefreshStates(List<AudioEndpoint> ends) {
      foreach (var a in ends) {
        try {
          uint state;
          a.Device.GetState(out state);
          a.State = state;
        } catch (COMException) { }
      }
    }

    public static string Describe(IEnumerable<AudioEndpoint> ends) {
      return string.Join(Environment.NewLine, ends.Select(a =>
        string.Format("{0} {1} / {2}: {3}; filter={4}; container={5}",
          a.Flow == 0 ? "Output" : "Input",
          a.Name,
          a.Friendly,
          a.State == 1 ? "ACTIVE" : "UNPLUGGED",
          a.Filter,
          a.Container)));
    }

    public static void WriteLog(string text) {
      try {
        File.WriteAllText(LogPath, DateTime.Now.ToString("s") + " " + text);
      } catch { }
    }

    static int SendKsCommand(IMMDeviceEnumerator en, string filter, bool connect, List<string> diag, string prefix) {
      var timer = Stopwatch.StartNew();
      try {
        IMMDevice d;
        en.GetDevice(filter, out d);
        object o;
        Guid id = IidKsControl;
        d.Activate(ref id, 23, IntPtr.Zero, out o);
        var ks = o as IKsControl;
        if (ks == null) {
          timer.Stop();
          diag.Add(string.Format("{0}0x80004002 ({1} ms) {2}", prefix, timer.ElapsedMilliseconds, filter));
          return unchecked((int)0x80004002);
        }
        var k = new KsPropertyData { set = KsPropSetBtAudio, id = connect ? 0u : 1u, flags = 1 };
        uint ret;
        int hr = ks.KsProperty(ref k, (uint)Marshal.SizeOf(typeof(KsPropertyData)), IntPtr.Zero, 0, out ret);
        timer.Stop();
        diag.Add(string.Format("{0}0x{1:X8} ({2} ms) {3}", prefix, hr, timer.ElapsedMilliseconds, filter));
        return hr;
      } catch (COMException ex) {
        timer.Stop();
        diag.Add(string.Format("{0}0x{1:X8} ({2} ms) {3}", prefix, ex.ErrorCode, timer.ElapsedMilliseconds, filter));
        return ex.ErrorCode;
      } catch (Exception ex) {
        timer.Stop();
        diag.Add(string.Format("{0}ERR ({1} ms) {2}: {3}", prefix, timer.ElapsedMilliseconds, filter, ex.Message));
        return unchecked((int)0x80004005);
      }
    }

    static bool WaitForFilterState(List<AudioEndpoint> ends, string filter, bool wantActive, AutoResetEvent signal, int timeoutMs) {
      var sw = Stopwatch.StartNew();
      while (true) {
        RefreshStates(ends);
        if (ends.Where(x => string.Equals(x.Filter, filter, StringComparison.OrdinalIgnoreCase))
            .All(x => (x.State == 1) == wantActive))
          return true;
        int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
        if (remaining <= 0) return false;
        signal.WaitOne(Math.Min(EventPollStepMs, remaining));
      }
    }

    static bool IsTargetStateReached(List<AudioEndpoint> ends, bool connect) {
      bool hasA2dp = HasStereoA2dpOutput(ends);
      bool headphonesActive = hasA2dp
        ? ends.Any(a => a.Flow == 0 && a.IsA2dp && a.State == 1)
        : ends.Any(a => a.Flow == 0 && a.State == 1);
      bool micActive = ends.Any(a => a.Flow == 1 && a.State == 1);
      bool anyActive = ends.Any(a => a.State == 1);
      return connect ? (headphonesActive && micActive) : !anyActive;
    }

    static bool WaitForTargetState(List<AudioEndpoint> ends, bool connect, AutoResetEvent signal, int timeoutMs) {
      var sw = Stopwatch.StartNew();
      while (true) {
        RefreshStates(ends);
        if (IsTargetStateReached(ends, connect)) return true;
        int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
        if (remaining <= 0) return false;
        signal.WaitOne(Math.Min(EventPollStepMs, remaining));
      }
    }

    public static SwitchResult ExecuteSwitch(string mode, Action<string> onProgress = null, bool writeLog = true, AudioDeviceProfile profile = null) {
      profile = profile ?? RayBanProfile;
      mode = (mode ?? "toggle").Trim().ToLowerInvariant();
      var totalSw = Stopwatch.StartNew();

      using (var mutex = new Mutex(false, profile.MutexName)) {
        bool acquired = false;
        try {
          try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
          if (!acquired) {
            return new SwitchResult {
              Profile = profile,
              Success = false,
              Busy = true,
              Headline = "Switch Already Running",
              ShortReason = "Another switch is in progress"
            };
          }

          if (mode != "toggle" && mode != "connect" && mode != "disconnect")
            throw new Exception("Unknown command: " + mode);

          var en = CreateEnumerator();
          var ends = FindTargetEndpoints(en, profile);
          var initialSnap = BuildSnapshot(profile, ends);
          bool anyActive = ends.Any(a => a.IsActive);
          bool connect = mode == "connect" || (mode == "toggle" && !anyActive);

          if ((connect && initialSnap.State == RayBanState.Connected) || (!connect && initialSnap.State == RayBanState.Released)) {
            totalSw.Stop();
            string alreadyMsg = FormatSuccessLogLine(profile, connect);
            string logText = alreadyMsg + Environment.NewLine + "Already in target state (" + totalSw.ElapsedMilliseconds + " ms)" + Environment.NewLine + Describe(ends);
            if (writeLog) WriteLog(logText);
            return new SwitchResult {
              Profile = profile,
              Success = true,
              TargetConnect = connect,
              ElapsedMs = totalSw.ElapsedMilliseconds,
              Retries = 0,
              Snapshot = initialSnap,
              Headline = connect ? "Surface Connected" : "iPhone Mode",
              ShortReason = connect ? "Mic & headphones already active" : "Surface already released",
              LogText = logText
            };
          }

          var allFilters = ends.Select(a => a.Filter).Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
          if (allFilters.Count == 0)
            throw new Exception("No Windows audio connection controls found for " + profile.ModelLabel + ".");

          var neededFilters = ends
            .Where(a => connect ? !a.IsActive : a.IsActive)
            .Select(a => a.Filter)
            .Where(f => !string.IsNullOrEmpty(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
          if (neededFilters.Count == 0) neededFilters = allFilters;

          var diag = new List<string>();
          int accepted = 0;
          int retries = 0;

          using (var signal = new AutoResetEvent(false)) {
            var notify = new SwitchNotifyClient(ends.Select(e => e.Id), signal);
            en.RegisterEndpointNotificationCallback(notify);
            try {
              if (!connect) {
                bool aclHandled = false;
                ulong targetMac;
                if (TryExtractTargetMac(ends, out targetMac)) {
                  if (onProgress != null) onProgress("Releasing Bluetooth link…");
                  if (TryDisconnectBluetoothAcl(targetMac, diag)) {
                    accepted++;
                    if (onProgress != null) onProgress("Verifying Surface release…");
                    if (WaitForTargetState(ends, false, signal, 3000)) {
                      aclHandled = true;
                    }
                  }
                }
                if (!aclHandled) {
                  RefreshStates(ends);
                  var fallbackFilters = ends
                    .Where(a => a.IsActive)
                    .Select(a => a.Filter)
                    .Where(f => !string.IsNullOrEmpty(f))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(f => f.IndexOf("bthhfenum", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1)
                    .ToList();
                  foreach (var f in fallbackFilters) {
                    bool isHfp = f.IndexOf("bthhfenum", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (onProgress != null) onProgress(isHfp ? "Releasing microphone…" : "Releasing headphones…");
                    int hr = SendKsCommand(en, f, false, diag, "");
                    if (hr >= 0) accepted++;
                    if (isHfp && fallbackFilters.Count > 1) {
                      var hfpSw = Stopwatch.StartNew();
                      bool hfpDown = WaitForFilterState(ends, f, false, signal, DisconnectHfpWaitMs);
                      diag.Add(string.Format("HFP_DOWN={0} ({1} ms)", hfpDown, hfpSw.ElapsedMilliseconds));
                      Thread.Sleep(DisconnectSettleAfterHfpMs);
                    }
                  }
                }
              } else {
                var ordered = neededFilters.OrderBy(f => f.IndexOf("bthhfenum", StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0).ToList();
                if (onProgress != null) onProgress("Connecting headphones & mic…");
                for (int i = 0; i < ordered.Count; i++) {
                  int hr = SendKsCommand(en, ordered[i], true, diag, "");
                  if (hr >= 0) accepted++;
                  if (i + 1 < ordered.Count) Thread.Sleep(ConnectStaggerMs);
                }
              }

              if (accepted == 0) {
                string dText = string.Join(Environment.NewLine, diag);
                throw new Exception("Windows rejected the connection request." + Environment.NewLine + dText);
              }

              if (onProgress != null) onProgress(connect ? "Verifying mic & headphones…" : "Verifying Surface release…");
              bool verified = WaitForTargetState(ends, connect, signal, connect ? ConnectVerifyWaitMs : DisconnectVerifyWaitMs);

              if (!verified) {
                retries++;
                if (onProgress != null) onProgress(connect ? "Retrying Bluetooth link…" : "Retrying release…");
                RefreshStates(ends);
                var pending = ends
                  .Where(x => connect ? !x.IsActive : x.IsActive)
                  .Select(x => x.Filter)
                  .Where(f => !string.IsNullOrEmpty(f))
                  .Distinct(StringComparer.OrdinalIgnoreCase)
                  .OrderBy(f => (!connect && f.IndexOf("bthhfenum", StringComparison.OrdinalIgnoreCase) >= 0) ? 0 : 1)
                  .ToList();

                foreach (var f in pending) {
                  bool isHfp = f.IndexOf("bthhfenum", StringComparison.OrdinalIgnoreCase) >= 0;
                  int hr = SendKsCommand(en, f, connect, diag, "Retry ");
                  if (hr >= 0) accepted++;
                  if (!connect && isHfp && pending.Count > 1) {
                    WaitForFilterState(ends, f, false, signal, 2500);
                    Thread.Sleep(DisconnectSettleAfterHfpMs);
                  } else if (pending.Count > 1) {
                    Thread.Sleep(150);
                  }
                }
                verified = WaitForTargetState(ends, connect, signal, connect ? ConnectRetryWaitMs : DisconnectRetryWaitMs);
              }

              if (!verified) {
                totalSw.Stop();
                var failSnap = BuildSnapshot(profile, ends);
                string reason = connect
                  ? (failSnap.HeadphonesActive || failSnap.MicActive
                    ? "Only one audio profile connected"
                    : profile.DisplayName + " may be in case, out of range, or asleep")
                  : "Audio endpoint stayed active on Surface";
                string fullErr = "Windows accepted the request, but the expected audio state was not verified. " + reason
                  + Environment.NewLine + string.Join(Environment.NewLine, diag)
                  + Environment.NewLine + Describe(ends);
                if (writeLog) WriteLog(fullErr);
                return new SwitchResult {
                  Profile = profile,
                  Success = false,
                  TargetConnect = connect,
                  ElapsedMs = totalSw.ElapsedMilliseconds,
                  Retries = retries,
                  Snapshot = failSnap,
                  Headline = "Switch Not Verified",
                  ShortReason = reason,
                  LogText = fullErr
                };
              }
            } finally {
              try { en.UnregisterEndpointNotificationCallback(notify); } catch { }
            }
          }

          var freshEnds = FindTargetEndpoints(en, profile);
          var finalSnap = BuildSnapshot(profile, freshEnds);
          bool valid = connect ? (finalSnap.State == RayBanState.Connected) : (finalSnap.State == RayBanState.Released);
          totalSw.Stop();

          if (!valid) {
            string changedErr = "Audio endpoints changed before final confirmation." + Environment.NewLine + Describe(freshEnds);
            if (writeLog) WriteLog(changedErr);
            return new SwitchResult {
              Profile = profile,
              Success = false,
              TargetConnect = connect,
              ElapsedMs = totalSw.ElapsedMilliseconds,
              Retries = retries,
              Snapshot = finalSnap,
              Headline = "Switch Not Verified",
              ShortReason = "State changed before confirmation",
              LogText = changedErr
            };
          }

          string okMsg = FormatSuccessLogLine(profile, connect);
          string okLog = okMsg
            + Environment.NewLine + string.Format("Device: {0}; Elapsed: {1} ms; Retries: {2}", profile.ModelLabel, totalSw.ElapsedMilliseconds, retries)
            + Environment.NewLine + string.Join(Environment.NewLine, diag)
            + Environment.NewLine + Describe(freshEnds);
          if (writeLog) WriteLog(okLog);

          return new SwitchResult {
            Profile = profile,
            Success = true,
            TargetConnect = connect,
            ElapsedMs = totalSw.ElapsedMilliseconds,
            Retries = retries,
            Snapshot = finalSnap,
            Headline = connect ? "Surface Connected" : "iPhone Mode",
            ShortReason = connect ? "Mic + headphones active" : "Surface released",
            LogText = okLog
          };
        } catch (Exception ex) {
          totalSw.Stop();
          if (writeLog) WriteLog(ex.Message);
          string friendlyReason = ex is COMException || ex is InvalidCastException
            ? "Windows audio service error; retry with " + profile.ShortcutText
            : (ex.Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Bluetooth error");
          return new SwitchResult {
            Profile = profile,
            Success = false,
            ElapsedMs = totalSw.ElapsedMilliseconds,
            Snapshot = GetSnapshot(profile),
            Headline = "Switch Failed",
            ShortReason = friendlyReason,
            LogText = ex.Message
          };
        } finally {
          if (acquired) {
            try { mutex.ReleaseMutex(); } catch { }
          }
        }
      }
    }

    static string FormatSuccessLogLine(AudioDeviceProfile profile, bool connect) {
      if (profile.Key == "rayban") {
        return connect
          ? "Glasses connected to Surface (mic and headphones)."
          : "Glasses released from Surface. iPhone may reconnect automatically.";
      }
      return connect
        ? profile.ModelLabel + " connected to Surface (mic and headphones)."
        : profile.ModelLabel + " released from Surface. iPhone may reconnect automatically.";
    }
  }
}
