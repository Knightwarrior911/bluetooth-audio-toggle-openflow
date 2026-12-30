using System;
using System.Windows.Forms;
using RayBanAudio;

// Standalone CLI / Start-menu wrapper for RayBanAudioCore.
// Usage: RayBanToggle.exe [toggle|connect|disconnect|status|inspect] [rayban|airpods]

class RayBanToggle {
  [STAThread]
  static int Main(string[] args) {
    bool silent = args.Length > 0;
    string mode = args.Length == 0 ? "toggle" : args[0].Trim().ToLowerInvariant();
    string devKey = args.Length >= 2 ? args[1].Trim().ToLowerInvariant() : "rayban";
    try {
      if (mode == "inspect") {
        string text = RayBanCore.Describe(RayBanCore.EnumerateAll());
        Console.WriteLine(text);
        RayBanCore.WriteLog(text);
        return 0;
      }

      var profile = RayBanCore.ResolveProfile(devKey);
      if (mode == "status") {
        var snap = RayBanCore.GetSnapshot(profile);
        if (snap.State == RayBanState.NotFound) {
          Console.WriteLine(snap.Error);
          RayBanCore.WriteLog(snap.Error);
          return 1;
        }
        string text = RayBanCore.Describe(snap.Endpoints);
        Console.WriteLine(text);
        RayBanCore.WriteLog(text);
        return 0;
      }

      var result = RayBanCore.ExecuteSwitch(mode, null, true, profile);
      if (result.Busy) return 0;
      if (!string.IsNullOrEmpty(result.LogText)) Console.WriteLine(result.LogText);
      if (!result.Success) {
        if (!silent) MessageBox.Show(result.LogText, profile.DisplayName + " switch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return 1;
      }
      return 0;
    } catch (Exception ex) {
      Console.WriteLine(ex.Message);
      RayBanCore.WriteLog(ex.Message);
      if (!silent) MessageBox.Show(ex.Message, "Audio switch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
      return 1;
    }
  }
}
