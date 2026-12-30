using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using RayBanAudio;

// Resident global audio switcher:
//   Win+F2 -> Ray-Ban Meta (RB Meta)
//   Win+F3 -> AirPods Pro (AirPods Pro)
// Features:
// - Per-pixel alpha GDI+ HiDPI desktop overlay with distinct Glasses and AirPods icons
// - Live vector tray icon, tooltip, and multi-device context menu
// - All Core Audio COM operations strictly on MTA threads (zero cross-STA E_NOINTERFACE)
// - Real-time IMMNotificationClient external connect/disconnect state synchronization

enum OverlayTheme {
  Switching,
  Connected,
  Released,
  Partial,
  Error
}

sealed class OverlayModel {
  public OverlayTheme Theme;
  public DeviceKind Kind;
  public string Title;
  public string Subtitle;
  public string TimeBadge;
  public string DeviceChip;
  public string ShortcutChip;
  public bool ShowChips;
  public bool HeadphonesActive;
  public bool MicActive;
  public bool ReleasedChip;
  public bool Animate;
  public float AnimPhase;
}

sealed class PolishedOverlay : Form {
  [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
  static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
    IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
  [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
  static extern IntPtr GetDC(IntPtr hWnd);
  [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
  static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
  [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
  static extern IntPtr CreateCompatibleDC(IntPtr hDC);
  [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
  static extern bool DeleteDC(IntPtr hdc);
  [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
  static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
  [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
  static extern bool DeleteObject(IntPtr hObject);
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

  [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
  [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
  [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

  const int ULW_ALPHA = 0x02;
  const byte AC_SRC_OVER = 0x00;
  const byte AC_SRC_ALPHA = 0x01;
  static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
  const uint SWP_NOACTIVATE = 0x0010;
  const uint SWP_SHOWWINDOW = 0x0040;

  readonly float _scale;
  readonly int _cardW, _cardH, _pad;
  readonly int _winW, _winH;
  byte _alpha = 0;
  byte _targetAlpha = 0;
  OverlayModel _model;

  public PolishedOverlay() {
    FormBorderStyle = FormBorderStyle.None;
    ShowInTaskbar = false;
    TopMost = true;
    StartPosition = FormStartPosition.Manual;

    using (var g = Graphics.FromHwnd(IntPtr.Zero)) {
      _scale = Math.Max(1.0f, g.DpiX / 96.0f);
    }
    _cardW = Px(364);
    _cardH = Px(104);
    _pad = Px(14);
    _winW = _cardW + _pad * 2;
    _winH = _cardH + _pad * 2;
    Size = new Size(_winW, _winH);
  }

  int Px(float v) { return (int)Math.Round(v * _scale); }
  float Pxf(float v) { return v * _scale; }

  protected override bool ShowWithoutActivation { get { return true; } }

  protected override CreateParams CreateParams {
    get {
      var p = base.CreateParams;
      // WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_TOPMOST
      p.ExStyle |= 0x00080000 | 0x08000000 | 0x00000080 | 0x00000020 | 0x00000008;
      return p;
    }
  }

  public void Present(OverlayModel model) {
    _model = model;
    _targetAlpha = 255;
    PositionBottomRight();
    if (!Visible) {
      Show();
      SetWindowPos(Handle, HWND_TOPMOST, Left, Top, _winW, _winH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }
    if (_alpha < 180) _alpha = 200;
    RenderFrame();
  }

  public void BeginFadeOut() {
    _targetAlpha = 0;
  }

  public void TickAnimation() {
    if (_model == null) return;
    bool needRedraw = false;

    if (_alpha < _targetAlpha) {
      int next = _alpha + 35;
      _alpha = (byte)(next > _targetAlpha ? _targetAlpha : next);
      needRedraw = true;
    } else if (_alpha > _targetAlpha) {
      int next = _alpha - 28;
      _alpha = (byte)(next < _targetAlpha ? _targetAlpha : next);
      needRedraw = true;
      if (_alpha == 0) {
        if (Visible) Hide();
        return;
      }
    }

    if (_model.Animate && Visible) {
      _model.AnimPhase = (_model.AnimPhase + 0.085f) % 1.0f;
      needRedraw = true;
    }

    if (needRedraw && Visible) RenderFrame();
  }

  void PositionBottomRight() {
    var area = Screen.FromPoint(Cursor.Position).WorkingArea;
    int margin = Px(18);
    int x = area.Right - _cardW - margin - _pad;
    int y = area.Bottom - _cardH - margin - _pad;
    if (Left != x || Top != y) Location = new Point(x, y);
  }

  public Bitmap RenderBitmap(OverlayModel m) {
    var bmp = new Bitmap(_winW, _winH, PixelFormat.Format32bppPArgb);
    using (var g = Graphics.FromImage(bmp)) {
      g.SmoothingMode = SmoothingMode.AntiAlias;
      g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
      g.PixelOffsetMode = PixelOffsetMode.HighQuality;
      g.Clear(Color.Transparent);

      Color accent, accentSoft, borderTint, pillBg;
      switch (m.Theme) {
        case OverlayTheme.Connected:
          accent = Color.FromArgb(52, 211, 153);
          accentSoft = Color.FromArgb(46, 52, 211, 153);
          borderTint = Color.FromArgb(95, 52, 211, 153);
          pillBg = Color.FromArgb(40, 52, 211, 153);
          break;
        case OverlayTheme.Released:
          accent = Color.FromArgb(96, 165, 250);
          accentSoft = Color.FromArgb(46, 96, 165, 250);
          borderTint = Color.FromArgb(95, 96, 165, 250);
          pillBg = Color.FromArgb(40, 96, 165, 250);
          break;
        case OverlayTheme.Error:
          accent = Color.FromArgb(248, 113, 113);
          accentSoft = Color.FromArgb(48, 248, 113, 113);
          borderTint = Color.FromArgb(105, 248, 113, 113);
          pillBg = Color.FromArgb(44, 248, 113, 113);
          break;
        default:
          accent = Color.FromArgb(251, 191, 36);
          accentSoft = Color.FromArgb(46, 251, 191, 36);
          borderTint = Color.FromArgb(95, 251, 191, 36);
          pillBg = Color.FromArgb(40, 251, 191, 36);
          break;
      }

      var cardRect = new RectangleF(_pad, _pad, _cardW, _cardH);
      float radius = Pxf(14);

      for (int s = 5; s >= 1; s--) {
        float spread = Pxf(s * 1.6f);
        var sr = new RectangleF(cardRect.X - spread * 0.4f, cardRect.Y + Pxf(2.5f) - spread * 0.2f, cardRect.Width + spread * 0.8f, cardRect.Height + spread * 0.8f);
        using (var sp = RoundedRect(sr, radius + spread * 0.3f))
        using (var sb = new SolidBrush(Color.FromArgb(14 + (5 - s) * 7, 4, 8, 16))) {
          g.FillPath(sb, sp);
        }
      }

      using (var cardPath = RoundedRect(cardRect, radius)) {
        using (var bg = new LinearGradientBrush(cardRect, Color.FromArgb(244, 20, 26, 38), Color.FromArgb(244, 14, 19, 29), LinearGradientMode.Vertical)) {
          g.FillPath(bg, cardPath);
        }

        g.SetClip(cardPath);
        var glowRect = new RectangleF(cardRect.X - Pxf(40), cardRect.Y - Pxf(40), Pxf(190), Pxf(190));
        using (var gp = new GraphicsPath()) {
          gp.AddEllipse(glowRect);
          using (var pgb = new PathGradientBrush(gp)) {
            pgb.CenterColor = Color.FromArgb(34, accent.R, accent.G, accent.B);
            pgb.SurroundColors = new[] { Color.FromArgb(0, accent.R, accent.G, accent.B) };
            g.FillPath(pgb, gp);
          }
        }

        var barRect = new RectangleF(cardRect.X + Pxf(4), cardRect.Y + Pxf(16), Pxf(3.5f), cardRect.Height - Pxf(32));
        using (var barPath = RoundedRect(barRect, Pxf(2)))
        using (var barBrush = new SolidBrush(accent)) {
          g.FillPath(barBrush, barPath);
        }

        if (m.Animate) {
          float trackY = cardRect.Bottom - Pxf(3.5f);
          using (var trackBg = new SolidBrush(Color.FromArgb(35, 255, 255, 255))) {
            g.FillRectangle(trackBg, cardRect.X, trackY, cardRect.Width, Pxf(3.5f));
          }
          float segW = cardRect.Width * 0.34f;
          float segX = cardRect.X - segW + (cardRect.Width + segW) * m.AnimPhase;
          using (var segBrush = new SolidBrush(accent)) {
            g.FillRectangle(segBrush, segX, trackY, segW, Pxf(3.5f));
          }
        }
        g.ResetClip();

        using (var pen = new Pen(borderTint, Pxf(1.1f))) {
          g.DrawPath(pen, cardPath);
        }
      }

      float badgeSize = Pxf(46);
      var badgeRect = new RectangleF(cardRect.X + Pxf(18), cardRect.Y + (cardRect.Height - badgeSize) / 2f, badgeSize, badgeSize);
      using (var bp = RoundedRect(badgeRect, Pxf(12)))
      using (var bb = new SolidBrush(accentSoft))
      using (var bpen = new Pen(Color.FromArgb(80, accent.R, accent.G, accent.B), Pxf(1))) {
        g.FillPath(bb, bp);
        g.DrawPath(bpen, bp);
      }
      DrawEmblemIcon(g, badgeRect, m.Theme, m.Kind, accent, m.AnimPhase);

      float textX = badgeRect.Right + Pxf(14);
      float textRight = cardRect.Right - Pxf(16);

      float timeWidth = 0;
      if (!string.IsNullOrEmpty(m.TimeBadge)) {
        using (var tf = new Font("Segoe UI Semibold", 8.5f, FontStyle.Regular, GraphicsUnit.Point)) {
          var tsz = g.MeasureString(m.TimeBadge, tf);
          float pw = tsz.Width + Pxf(12);
          float ph = Pxf(20);
          var pr = new RectangleF(textRight - pw, cardRect.Y + Pxf(14), pw, ph);
          timeWidth = pw + Pxf(8);
          using (var pp = RoundedRect(pr, Pxf(6)))
          using (var pb = new SolidBrush(pillBg))
          using (var tb = new SolidBrush(accent)) {
            g.FillPath(pb, pp);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(m.TimeBadge, tf, tb, pr, sf);
          }
        }
      }

      using (var titleFont = new Font("Segoe UI Semibold", 11.5f, FontStyle.Regular, GraphicsUnit.Point))
      using (var titleBrush = new SolidBrush(Color.FromArgb(245, 248, 255))) {
        var titleRect = new RectangleF(textX, cardRect.Y + Pxf(12), Math.Max(Pxf(80), textRight - textX - timeWidth), Pxf(24));
        var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(m.Title ?? "", titleFont, titleBrush, titleRect, sf);
      }

      using (var subFont = new Font("Segoe UI", 8.8f, FontStyle.Regular, GraphicsUnit.Point))
      using (var subBrush = new SolidBrush(Color.FromArgb(182, 194, 214))) {
        var subRect = new RectangleF(textX, cardRect.Y + Pxf(37), textRight - textX, Pxf(20));
        var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(m.Subtitle ?? "", subFont, subBrush, subRect, sf);
      }

      float chipY = cardRect.Y + Pxf(65);
      float chipX = textX;
      if (m.ShowChips) {
        if (m.ReleasedChip) {
          chipX += DrawChip(g, chipX, chipY, "Windows Released", Color.FromArgb(96, 165, 250), true) + Pxf(7);
          if (!string.IsNullOrEmpty(m.ShortcutChip))
            DrawChip(g, chipX, chipY, m.ShortcutChip, Color.FromArgb(148, 163, 184), false);
        } else {
          chipX += DrawChip(g, chipX, chipY, m.HeadphonesActive ? "Audio ON" : "Audio OFF",
            m.HeadphonesActive ? Color.FromArgb(52, 211, 153) : Color.FromArgb(148, 163, 184), m.HeadphonesActive) + Pxf(7);
          chipX += DrawChip(g, chipX, chipY, m.MicActive ? "Mic ON" : "Mic OFF",
            m.MicActive ? Color.FromArgb(52, 211, 153) : Color.FromArgb(251, 191, 36), m.MicActive) + Pxf(7);
          if (!string.IsNullOrEmpty(m.ShortcutChip))
            DrawChip(g, chipX, chipY, m.ShortcutChip, Color.FromArgb(148, 163, 184), false);
        }
      } else {
        if (!string.IsNullOrEmpty(m.DeviceChip))
          chipX += DrawChip(g, chipX, chipY, m.DeviceChip, Color.FromArgb(148, 163, 184), false) + Pxf(7);
        if (!string.IsNullOrEmpty(m.ShortcutChip))
          DrawChip(g, chipX, chipY, m.ShortcutChip, Color.FromArgb(148, 163, 184), false);
      }
    }
    return bmp;
  }

  float DrawChip(Graphics g, float x, float y, string text, Color tint, bool active) {
    using (var f = new Font("Segoe UI Semibold", 8.0f, FontStyle.Regular, GraphicsUnit.Point)) {
      var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
      var sz = g.MeasureString(text, f, PointF.Empty, sf);
      float dotSpace = Pxf(11);
      float padX = Pxf(8.5f);
      float w = sz.Width + padX * 2f + (active ? dotSpace : 0);
      float h = Pxf(22);
      var r = new RectangleF(x, y, w, h);
      using (var p = RoundedRect(r, Pxf(6)))
      using (var bg = new SolidBrush(active ? Color.FromArgb(36, tint.R, tint.G, tint.B) : Color.FromArgb(24, 255, 255, 255)))
      using (var border = new Pen(active ? Color.FromArgb(85, tint.R, tint.G, tint.B) : Color.FromArgb(40, 255, 255, 255), Pxf(0.9f))) {
        g.FillPath(bg, p);
        g.DrawPath(border, p);
      }
      float textLeft = x + padX;
      if (active) {
        using (var db = new SolidBrush(tint)) {
          g.FillEllipse(db, textLeft, y + (h - Pxf(6)) / 2f, Pxf(6), Pxf(6));
        }
        textLeft += dotSpace;
      }
      var textRect = new RectangleF(textLeft, y, sz.Width + Pxf(1), h);
      using (var tb = new SolidBrush(active ? Color.FromArgb(236, 244, 255) : Color.FromArgb(172, 184, 204))) {
        g.DrawString(text, f, tb, textRect, sf);
      }
      return w;
    }
  }

  void DrawEmblemIcon(Graphics g, RectangleF r, OverlayTheme theme, DeviceKind kind, Color accent, float phase) {
    float cx = r.X + r.Width / 2f;
    float cy = r.Y + r.Height / 2f;

    if (theme == OverlayTheme.Switching) {
      float arcD = r.Width * 0.78f;
      using (var trackPen = new Pen(Color.FromArgb(45, accent.R, accent.G, accent.B), Pxf(2.2f)))
      using (var spinPen = new Pen(accent, Pxf(2.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
        g.DrawEllipse(trackPen, cx - arcD / 2f, cy - arcD / 2f, arcD, arcD);
        g.DrawArc(spinPen, cx - arcD / 2f, cy - arcD / 2f, arcD, arcD, phase * 360f - 90f, 115f);
      }
      if (kind == DeviceKind.Earbuds) DrawEarbudsGlyph(g, cx, cy, Pxf(15), accent);
      else DrawGlassesGlyph(g, cx, cy, Pxf(16), accent);
    } else if (theme == OverlayTheme.Connected) {
      if (kind == DeviceKind.Earbuds) DrawEarbudsGlyph(g, cx, cy - Pxf(5), Pxf(20), accent);
      else DrawGlassesGlyph(g, cx, cy - Pxf(5), Pxf(24), accent);
      using (var pen = new Pen(Color.FromArgb(235, 255, 248), Pxf(2.0f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) {
        g.DrawLines(pen, new[] {
          new PointF(cx - Pxf(5), cy + Pxf(9f)),
          new PointF(cx - Pxf(1.2f), cy + Pxf(12.5f)),
          new PointF(cx + Pxf(5.5f), cy + Pxf(6f))
        });
      }
    } else if (theme == OverlayTheme.Released) {
      float pw = Pxf(16), ph = Pxf(26);
      var pr = new RectangleF(cx - pw / 2f, cy - ph / 2f, pw, ph);
      using (var p = RoundedRect(pr, Pxf(3.5f)))
      using (var pen = new Pen(accent, Pxf(2.0f)))
      using (var fill = new SolidBrush(Color.FromArgb(30, accent.R, accent.G, accent.B))) {
        g.FillPath(fill, p);
        g.DrawPath(pen, p);
      }
      using (var pen = new Pen(accent, Pxf(1.6f)) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
        g.DrawLine(pen, cx - Pxf(3), pr.Bottom - Pxf(4), cx + Pxf(3), pr.Bottom - Pxf(4));
      }
    } else {
      using (var pen = new Pen(accent, Pxf(2.2f)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }) {
        var pts = new[] {
          new PointF(cx, cy - Pxf(11)),
          new PointF(cx + Pxf(12), cy + Pxf(9.5f)),
          new PointF(cx - Pxf(12), cy + Pxf(9.5f))
        };
        g.DrawPolygon(pen, pts);
        g.DrawLine(pen, cx, cy - Pxf(4), cx, cy + Pxf(2.5f));
      }
      using (var b = new SolidBrush(accent)) {
        g.FillEllipse(b, cx - Pxf(1.3f), cy + Pxf(5), Pxf(2.6f), Pxf(2.6f));
      }
    }
  }

  void DrawGlassesGlyph(Graphics g, float cx, float cy, float width, Color color) {
    float lensW = width * 0.39f;
    float lensH = width * 0.28f;
    float gap = width * 0.14f;
    using (var pen = new Pen(color, Pxf(1.9f)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }) {
      var left = new RectangleF(cx - gap / 2f - lensW, cy - lensH / 2f, lensW, lensH);
      var right = new RectangleF(cx + gap / 2f, cy - lensH / 2f, lensW, lensH);
      using (var lp = RoundedRect(left, Pxf(2.5f)))
      using (var rp = RoundedRect(right, Pxf(2.5f))) {
        g.DrawPath(pen, lp);
        g.DrawPath(pen, rp);
      }
      g.DrawLine(pen, left.Right, cy - lensH * 0.15f, right.Left, cy - lensH * 0.15f);
    }
  }

  void DrawEarbudsGlyph(Graphics g, float cx, float cy, float size, Color color) {
    float headR = size * 0.22f;
    float dx = size * 0.28f;
    float topY = cy - size * 0.24f;
    float stemH = size * 0.44f;
    using (var pen = new Pen(color, Pxf(2.0f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
    using (var fill = new SolidBrush(color)) {
      // Left AirPod head + stem
      g.FillEllipse(fill, cx - dx - headR, topY - headR, headR * 2f, headR * 2f);
      g.DrawLine(pen, cx - dx + headR * 0.45f, topY + headR * 0.5f, cx - dx + headR * 0.85f, topY + stemH);
      // Right AirPod head + stem
      g.FillEllipse(fill, cx + dx - headR, topY - headR, headR * 2f, headR * 2f);
      g.DrawLine(pen, cx + dx - headR * 0.45f, topY + headR * 0.5f, cx + dx - headR * 0.85f, topY + stemH);
    }
  }

  static GraphicsPath RoundedRect(RectangleF r, float radius) {
    float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
    var p = new GraphicsPath();
    p.AddArc(r.X, r.Y, d, d, 180, 90);
    p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
    p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
    p.CloseFigure();
    return p;
  }

  void RenderFrame() {
    if (_model == null || !IsHandleCreated) return;
    using (var bmp = RenderBitmap(_model)) {
      ApplyLayeredBitmap(bmp, _alpha);
    }
  }

  void ApplyLayeredBitmap(Bitmap bmp, byte opacity) {
    IntPtr screenDc = GetDC(IntPtr.Zero);
    IntPtr memDc = CreateCompatibleDC(screenDc);
    IntPtr hBitmap = IntPtr.Zero;
    IntPtr oldBitmap = IntPtr.Zero;
    try {
      hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
      oldBitmap = SelectObject(memDc, hBitmap);
      var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
      var src = new POINT { x = 0, y = 0 };
      var dst = new POINT { x = Left, y = Top };
      var blend = new BLENDFUNCTION {
        BlendOp = AC_SRC_OVER,
        BlendFlags = 0,
        SourceConstantAlpha = opacity,
        AlphaFormat = AC_SRC_ALPHA
      };
      UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
    } finally {
      if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
      if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
      DeleteDC(memDc);
      ReleaseDC(IntPtr.Zero, screenDc);
    }
  }
}

static class TrayIconFactory {
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool DestroyIcon(IntPtr hIcon);

  public static Icon Create(Color accent, bool pulseRing) {
    int s = 32;
    using (var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb))
    using (var g = Graphics.FromImage(bmp)) {
      g.SmoothingMode = SmoothingMode.AntiAlias;
      g.Clear(Color.Transparent);

      using (var bg = new SolidBrush(Color.FromArgb(242, 18, 24, 36)))
      using (var ring = new Pen(accent, pulseRing ? 3.2f : 2.6f)) {
        g.FillEllipse(bg, 2, 2, s - 4, s - 4);
        g.DrawEllipse(ring, 2.5f, 2.5f, s - 5, s - 5);
      }

      // Clean audio/headset glyph inside circular badge
      using (var pen = new Pen(accent, 2.1f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }) {
        g.DrawArc(pen, 7.5f, 7.5f, 17f, 17f, 185, 170);
        g.DrawRectangle(pen, 7.0f, 15.0f, 3.8f, 7.5f);
        g.DrawRectangle(pen, 21.2f, 15.0f, 3.8f, 7.5f);
      }

      IntPtr hIcon = bmp.GetHicon();
      try {
        return (Icon)Icon.FromHandle(hIcon).Clone();
      } finally {
        DestroyIcon(hIcon);
      }
    }
  }
}

sealed class RayBanHotkey : NativeWindow {
  [DllImport("user32.dll", SetLastError = true)]
  static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
  [DllImport("user32.dll")]
  static extern bool UnregisterHotKey(IntPtr window, int id);
  [DllImport("user32.dll")]
  static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
  [DllImport("user32.dll")]
  static extern bool SetProcessDPIAware();

  const int HOTKEY_RAYBAN = 7802;
  const int HOTKEY_AIRPODS = 7803;
  const int WM_HOTKEY = 0x0312;
  const uint MOD_WIN_NOREPEAT = 0x4008;
  const uint VK_F2 = 0x71;
  const uint VK_F3 = 0x72;

  static readonly string LogFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hotkey-status.txt");
  static readonly Color ColGreen = Color.FromArgb(52, 211, 153);
  static readonly Color ColBlue = Color.FromArgb(96, 165, 250);
  static readonly Color ColAmber = Color.FromArgb(251, 191, 36);
  static readonly Color ColRed = Color.FromArgb(248, 113, 113);

  readonly PolishedOverlay _overlay;
  readonly NotifyIcon _tray;
  readonly Icon _iconGreen, _iconBlue, _iconAmber, _iconRed;
  readonly Dictionary<string, ToolStripMenuItem> _menuStatus = new Dictionary<string, ToolStripMenuItem>();
  readonly Dictionary<string, string> _lastStateKeys = new Dictionary<string, string>();
  readonly Dictionary<string, AudioSnapshot> _lastSnapshots = new Dictionary<string, AudioSnapshot>();
  readonly HashSet<string> _switchingKeys = new HashSet<string>();
  readonly System.Windows.Forms.Timer _uiTimer;
  readonly System.Windows.Forms.Timer _reconcileTimer;
  ExternalStateWatcher _watcher;

  volatile bool _disposing;
  int _syncInFlight;
  volatile string _progressStep = "Waiting for Bluetooth…";
  AudioDeviceProfile _activeSwitchProfile;
  AudioDeviceProfile _lastInteractedProfile = RayBanCore.RayBanProfile;
  Stopwatch _switchSw;
  DateTime _hideAt = DateTime.MinValue;
  DateTime _lastExternalSignal = DateTime.MinValue;
  bool _pendingExternalCheck;
  OverlayModel _activeModel;

  public RayBanHotkey() {
    CreateHandle(new CreateParams());
    if (!RegisterHotKey(Handle, HOTKEY_RAYBAN, MOD_WIN_NOREPEAT, VK_F2))
      throw new Win32Exception(Marshal.GetLastWin32Error());
    if (!RegisterHotKey(Handle, HOTKEY_AIRPODS, MOD_WIN_NOREPEAT, VK_F3)) {
      UnregisterHotKey(Handle, HOTKEY_RAYBAN);
      throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    _iconGreen = TrayIconFactory.Create(ColGreen, false);
    _iconBlue = TrayIconFactory.Create(ColBlue, false);
    _iconAmber = TrayIconFactory.Create(ColAmber, true);
    _iconRed = TrayIconFactory.Create(ColRed, false);

    _overlay = new PolishedOverlay();
    IntPtr unusedHandle = _overlay.Handle;

    var menu = new ContextMenuStrip();
    foreach (var p in RayBanCore.AllProfiles) {
      var item = new ToolStripMenuItem(p.DisplayName + ": Checking…") { Enabled = false };
      _menuStatus[p.Key] = item;
      menu.Items.Add(item);
    }
    menu.Items.Add(new ToolStripSeparator());
    foreach (var p in RayBanCore.AllProfiles) {
      var prof = p;
      menu.Items.Add(string.Format("Toggle {0} ({1})", prof.DisplayName, prof.ShortcutText), null, (s, e) => TriggerSwitch(prof, "toggle"));
    }
    menu.Items.Add(new ToolStripSeparator());
    foreach (var p in RayBanCore.AllProfiles) {
      var prof = p;
      var sub = new ToolStripMenuItem(prof.DisplayName + " (" + prof.ModelLabel + ")");
      sub.DropDownItems.Add("Connect to Windows", null, (s, e) => TriggerSwitch(prof, "connect"));
      sub.DropDownItems.Add("Release to iPhone", null, (s, e) => TriggerSwitch(prof, "disconnect"));
      sub.DropDownItems.Add("Show Live Status", null, (s, e) => ShowCurrentLiveStatus(prof, true));
      menu.Items.Add(sub);
    }
    menu.Items.Add(new ToolStripSeparator());
    menu.Items.Add("Exit", null, (s, e) => Application.Exit());

    _tray = new NotifyIcon {
      Icon = _iconAmber,
      Text = "Audio Switch • Win+F2 / Win+F3",
      ContextMenuStrip = menu,
      Visible = true
    };
    _tray.MouseClick += (s, e) => {
      if (e.Button == MouseButtons.Left) ShowCurrentLiveStatus(PickPrimaryDisplayProfile(), true);
    };

    _uiTimer = new System.Windows.Forms.Timer { Interval = 33 };
    _uiTimer.Tick += (s, e) => OnUiTick();
    _uiTimer.Start();

    _reconcileTimer = new System.Windows.Forms.Timer { Interval = 5000 };
    _reconcileTimer.Tick += (s, e) => {
      if (!IsAnySwitching) SyncAllLiveStatesAsync(false, null);
    };
    _reconcileTimer.Start();

    ThreadPool.QueueUserWorkItem(_ => {
      try {
        _watcher = new ExternalStateWatcher(() => {
          if (!IsAnySwitching && !_disposing) {
            _lastExternalSignal = DateTime.UtcNow;
            _pendingExternalCheck = true;
          }
        });
      } catch { }

      var snaps = QueryAllSnapshots();
      string summary = string.Join(", ", snaps.Select(x => x.Profile.Key + "=" + x.StateKey));
      WriteHotkeyLog("Registered Win+F2 (Ray-Ban) & Win+F3 (AirPods) | " + summary);
      PostToUi(() => ApplySnapshots(snaps, false, null));
    });
  }

  bool IsAnySwitching { get { return _switchingKeys.Count > 0; } }

  AudioDeviceProfile PickPrimaryDisplayProfile() {
    // Show whichever device is currently connected on Windows, or fall back to last used.
    foreach (var p in RayBanCore.AllProfiles) {
      AudioSnapshot snap;
      if (_lastSnapshots.TryGetValue(p.Key, out snap) && snap.State == RayBanState.Connected)
        return p;
    }
    return _lastInteractedProfile ?? RayBanCore.RayBanProfile;
  }

  static List<AudioSnapshot> QueryAllSnapshots() {
    var list = new List<AudioSnapshot>();
    foreach (var p in RayBanCore.AllProfiles) {
      list.Add(RayBanCore.GetSnapshot(p));
    }
    return list;
  }

  void PostToUi(Action action) {
    if (_disposing) return;
    try {
      if (_overlay != null && !_overlay.IsDisposed && _overlay.IsHandleCreated) {
        _overlay.BeginInvoke(action);
      }
    } catch { }
  }

  static void WriteHotkeyLog(string line, bool append = false) {
    try {
      string entry = DateTime.Now.ToString("s") + " " + line;
      if (append) File.AppendAllText(LogFile, Environment.NewLine + entry);
      else File.WriteAllText(LogFile, entry);
    } catch { }
  }

  void SyncAllLiveStatesAsync(bool showOverlayOnChange, AudioDeviceProfile forceShowProfile) {
    if (Interlocked.CompareExchange(ref _syncInFlight, 1, 0) != 0) return;
    ThreadPool.QueueUserWorkItem(_ => {
      try {
        var snaps = QueryAllSnapshots();
        PostToUi(() => ApplySnapshots(snaps, showOverlayOnChange, forceShowProfile));
      } finally {
        Interlocked.Exchange(ref _syncInFlight, 0);
      }
    });
  }

  void ApplySnapshots(List<AudioSnapshot> snaps, bool showOverlayOnChange, AudioDeviceProfile forceShowProfile) {
    AudioSnapshot changedSnap = null;
    AudioSnapshot forcedSnap = null;

    foreach (var snap in snaps) {
      string key = snap.Profile.Key;
      string prev;
      bool changed = _lastStateKeys.TryGetValue(key, out prev) && !string.IsNullOrEmpty(prev) && prev != snap.StateKey;
      _lastStateKeys[key] = snap.StateKey;
      _lastSnapshots[key] = snap;

      ToolStripMenuItem item;
      if (_menuStatus.TryGetValue(key, out item)) {
        item.Text = FormatMenuStatus(snap);
      }
      if (changed && changedSnap == null) changedSnap = snap;
      if (forceShowProfile != null && forceShowProfile.Key == key) forcedSnap = snap;
    }

    UpdateTraySummary();

    if (!IsAnySwitching) {
      if (forcedSnap != null) {
        ShowSnapshotOverlay(forcedSnap, forcedSnap.Profile.ModelLabel + " • Live verified status", null, 3.5);
      } else if (showOverlayOnChange && changedSnap != null) {
        ShowSnapshotOverlay(changedSnap, changedSnap.Profile.ModelLabel + " • Updated automatically", null, 3.2);
      }
    }
  }

  static string FormatMenuStatus(AudioSnapshot snap) {
    string name = snap.Profile.DisplayName + " (" + snap.Profile.ShortcutText + ")";
    switch (snap.State) {
      case RayBanState.Connected: return name + ": Windows Connected";
      case RayBanState.Released: return name + ": iPhone Mode";
      case RayBanState.Partial:
        return string.Format("{0}: Partial (Audio {1}, Mic {2})", name, snap.HeadphonesActive ? "ON" : "OFF", snap.MicActive ? "ON" : "OFF");
      default: return name + ": Not Found";
    }
  }

  static string ShortStateWord(AudioSnapshot snap) {
    if (snap == null) return "?";
    switch (snap.State) {
      case RayBanState.Connected: return "Windows";
      case RayBanState.Released: return "iPhone";
      case RayBanState.Partial: return "Partial";
      default: return "Missing";
    }
  }

  void UpdateTraySummary() {
    if (IsAnySwitching) {
      _tray.Icon = _iconAmber;
      _tray.Text = _activeSwitchProfile != null
        ? "Switching " + _activeSwitchProfile.DisplayName + "…"
        : "Switching audio…";
      return;
    }

    AudioSnapshot rb, ap;
    _lastSnapshots.TryGetValue("rayban", out rb);
    _lastSnapshots.TryGetValue("airpods", out ap);

    bool anyConnected = (rb != null && rb.State == RayBanState.Connected) || (ap != null && ap.State == RayBanState.Connected);
    bool anyPartial = (rb != null && rb.State == RayBanState.Partial) || (ap != null && ap.State == RayBanState.Partial);
    bool allMissing = (rb == null || rb.State == RayBanState.NotFound) && (ap == null || ap.State == RayBanState.NotFound);

    if (anyPartial) _tray.Icon = _iconAmber;
    else if (anyConnected) _tray.Icon = _iconGreen;
    else if (allMissing) _tray.Icon = _iconRed;
    else _tray.Icon = _iconBlue;

    // NotifyIcon.Text must be <= 63 chars
    string tip = string.Format("RB: {0} • AirPods: {1} (Win+F2/F3)", ShortStateWord(rb), ShortStateWord(ap));
    if (tip.Length > 63) tip = tip.Substring(0, 63);
    _tray.Text = tip;
  }

  void ShowCurrentLiveStatus(AudioDeviceProfile profile, bool userRequested) {
    if (IsAnySwitching) {
      ShowSwitchingOverlay(_activeSwitchProfile ?? profile);
      return;
    }
    _lastInteractedProfile = profile;
    SyncAllLiveStatesAsync(false, userRequested ? profile : null);
  }

  void ShowSnapshotOverlay(AudioSnapshot snap, string subtitleOverride, string timeBadge, double durationSec) {
    var prof = snap.Profile ?? RayBanCore.RayBanProfile;
    OverlayModel m;
    switch (snap.State) {
      case RayBanState.Connected:
        m = new OverlayModel {
          Theme = OverlayTheme.Connected,
          Kind = prof.Kind,
          Title = prof.DisplayName + " on Windows",
          Subtitle = subtitleOverride ?? (prof.ModelLabel + " • Mic & headphones active"),
          TimeBadge = timeBadge,
          DeviceChip = prof.ModelLabel,
          ShortcutChip = prof.ShortcutText,
          ShowChips = true,
          HeadphonesActive = true,
          MicActive = true
        };
        break;
      case RayBanState.Released:
        m = new OverlayModel {
          Theme = OverlayTheme.Released,
          Kind = prof.Kind,
          Title = prof.DisplayName + " • iPhone Mode",
          Subtitle = subtitleOverride ?? ("Windows released • Ready for iPhone"),
          TimeBadge = timeBadge,
          DeviceChip = prof.ModelLabel,
          ShortcutChip = prof.ShortcutText,
          ShowChips = true,
          ReleasedChip = true
        };
        break;
      case RayBanState.Partial:
        m = new OverlayModel {
          Theme = OverlayTheme.Partial,
          Kind = prof.Kind,
          Title = prof.DisplayName + " Partial",
          Subtitle = "Press " + prof.ShortcutText + " to reconnect or release",
          TimeBadge = timeBadge,
          DeviceChip = prof.ModelLabel,
          ShortcutChip = prof.ShortcutText,
          ShowChips = true,
          HeadphonesActive = snap.HeadphonesActive,
          MicActive = snap.MicActive
        };
        break;
      default:
        m = new OverlayModel {
          Theme = OverlayTheme.Error,
          Kind = prof.Kind,
          Title = prof.DisplayName + " Not Found",
          Subtitle = "Check Bluetooth pairing for " + prof.ModelLabel,
          TimeBadge = timeBadge,
          DeviceChip = prof.ModelLabel,
          ShortcutChip = prof.ShortcutText,
          ShowChips = false
        };
        break;
    }
    _activeModel = m;
    _overlay.Present(m);
    _hideAt = DateTime.Now.AddSeconds(durationSec);
  }

  void ShowSwitchingOverlay(AudioDeviceProfile prof) {
    double secs = _switchSw != null ? _switchSw.Elapsed.TotalSeconds : 0.0;
    _activeModel = new OverlayModel {
      Theme = OverlayTheme.Switching,
      Kind = prof.Kind,
      Title = "Switching " + prof.DisplayName,
      Subtitle = _progressStep,
      TimeBadge = secs.ToString("0.0") + " s",
      DeviceChip = prof.ModelLabel,
      ShortcutChip = prof.ShortcutText,
      ShowChips = false,
      Animate = true,
      AnimPhase = _activeModel != null ? _activeModel.AnimPhase : 0f
    };
    _overlay.Present(_activeModel);
    _hideAt = DateTime.MaxValue;
  }

  void TriggerSwitch(AudioDeviceProfile profile, string mode) {
    if (_switchingKeys.Contains(profile.Key)) {
      ShowSwitchingOverlay(profile);
      return;
    }

    _switchingKeys.Add(profile.Key);
    _activeSwitchProfile = profile;
    _lastInteractedProfile = profile;
    _pendingExternalCheck = false;
    _progressStep = "Checking " + profile.ModelLabel + "…";
    _switchSw = Stopwatch.StartNew();
    UpdateTraySummary();
    ShowSwitchingOverlay(profile);
    WriteHotkeyLog(string.Format("{0} triggered {1} ({2})", profile.ShortcutText, mode, profile.Key));

    var worker = new Thread(() => {
      SwitchResult res = RayBanCore.ExecuteSwitch(mode, step => {
        _progressStep = step;
      }, true, profile);
      PostToUi(() => OnSwitchCompleted(profile, res));
    });
    worker.IsBackground = true;
    worker.SetApartmentState(ApartmentState.MTA);
    worker.Start();
  }

  void OnSwitchCompleted(AudioDeviceProfile profile, SwitchResult res) {
    _switchingKeys.Remove(profile.Key);
    if (_activeSwitchProfile != null && _activeSwitchProfile.Key == profile.Key) {
      if (_switchSw != null) _switchSw.Stop();
    }
    string elapsedText = (res.ElapsedMs / 1000.0).ToString("0.0") + " s";

    if (res.Busy) {
      SyncAllLiveStatesAsync(false, null);
      return;
    }

    if (res.Snapshot != null) {
      _lastStateKeys[profile.Key] = res.Snapshot.StateKey;
      _lastSnapshots[profile.Key] = res.Snapshot;
      ToolStripMenuItem item;
      if (_menuStatus.TryGetValue(profile.Key, out item)) item.Text = FormatMenuStatus(res.Snapshot);
    }
    UpdateTraySummary();

    if (res.Success && res.Snapshot != null) {
      string sub = res.Snapshot.State == RayBanState.Connected
        ? profile.ModelLabel + " • Mic & headphones active"
        : "Windows released • Ready for iPhone";
      ShowSnapshotOverlay(res.Snapshot, sub, elapsedText, 3.8);
      WriteHotkeyLog(string.Format("{0} completed in {1}; exit=0; state={2}; retries={3}", profile.Key, elapsedText, res.Snapshot.State, res.Retries), true);
    } else {
      _tray.Icon = _iconRed;
      _activeModel = new OverlayModel {
        Theme = OverlayTheme.Error,
        Kind = profile.Kind,
        Title = profile.DisplayName + " Not Verified",
        Subtitle = res.ShortReason ?? ("Check Bluetooth or press " + profile.ShortcutText),
        TimeBadge = elapsedText,
        DeviceChip = profile.ModelLabel,
        ShortcutChip = profile.ShortcutText,
        ShowChips = res.Snapshot != null && res.Snapshot.State == RayBanState.Partial,
        HeadphonesActive = res.Snapshot != null && res.Snapshot.HeadphonesActive,
        MicActive = res.Snapshot != null && res.Snapshot.MicActive
      };
      _overlay.Present(_activeModel);
      _hideAt = DateTime.Now.AddSeconds(5.5);
      WriteHotkeyLog(string.Format("{0} failed in {1}; exit=1; reason={2}", profile.Key, elapsedText, res.ShortReason), true);
    }
  }

  void OnUiTick() {
    if (IsAnySwitching && _activeModel != null && _switchSw != null) {
      _activeModel.Subtitle = _progressStep;
      _activeModel.TimeBadge = _switchSw.Elapsed.TotalSeconds.ToString("0.0") + " s";
    } else if (_pendingExternalCheck && (DateTime.UtcNow - _lastExternalSignal).TotalMilliseconds >= 650) {
      _pendingExternalCheck = false;
      SyncAllLiveStatesAsync(true, null);
    }

    if (!IsAnySwitching && _overlay.Visible && DateTime.Now >= _hideAt) {
      _overlay.BeginFadeOut();
    }

    _overlay.TickAnimation();
  }

  protected override void WndProc(ref Message m) {
    if (m.Msg == WM_HOTKEY) {
      int id = m.WParam.ToInt32();
      if (id == HOTKEY_RAYBAN) TriggerSwitch(RayBanCore.RayBanProfile, "toggle");
      else if (id == HOTKEY_AIRPODS) TriggerSwitch(RayBanCore.AirPodsProfile, "toggle");
    }
    base.WndProc(ref m);
  }

  public void Cleanup() {
    _disposing = true;
    try { _uiTimer.Stop(); _uiTimer.Dispose(); } catch { }
    try { _reconcileTimer.Stop(); _reconcileTimer.Dispose(); } catch { }
    try { if (_watcher != null) _watcher.Dispose(); } catch { }
    try { _tray.Visible = false; _tray.Dispose(); } catch { }
    try { _overlay.Close(); _overlay.Dispose(); } catch { }
    try { _iconGreen.Dispose(); _iconBlue.Dispose(); _iconAmber.Dispose(); _iconRed.Dispose(); } catch { }
    try { UnregisterHotKey(Handle, HOTKEY_RAYBAN); } catch { }
    try { UnregisterHotKey(Handle, HOTKEY_AIRPODS); } catch { }
    try { DestroyHandle(); } catch { }
  }

  static void EnableDpiAwareness() {
    try {
      if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware();
    } catch {
      try { SetProcessDPIAware(); } catch { }
    }
  }

  static int RenderPreviewSheet(string outPath) {
    var ov = new PolishedOverlay();
    var models = new[] {
      new OverlayModel { Theme = OverlayTheme.Switching, Kind = DeviceKind.Glasses, Title = "Switching Ray-Ban", Subtitle = "Releasing Bluetooth link…", TimeBadge = "0.3 s", DeviceChip = "RB Meta", ShortcutChip = "Win+F2", Animate = true, AnimPhase = 0.35f },
      new OverlayModel { Theme = OverlayTheme.Connected, Kind = DeviceKind.Glasses, Title = "Ray-Ban on Windows", Subtitle = "RB Meta • Mic & headphones active", TimeBadge = "1.6 s", DeviceChip = "RB Meta", ShortcutChip = "Win+F2", ShowChips = true, HeadphonesActive = true, MicActive = true },
      new OverlayModel { Theme = OverlayTheme.Released, Kind = DeviceKind.Glasses, Title = "Ray-Ban • iPhone Mode", Subtitle = "Windows released • Ready for iPhone", TimeBadge = "0.6 s", DeviceChip = "RB Meta", ShortcutChip = "Win+F2", ShowChips = true, ReleasedChip = true },
      new OverlayModel { Theme = OverlayTheme.Switching, Kind = DeviceKind.Earbuds, Title = "Switching AirPods", Subtitle = "Connecting headphones & mic…", TimeBadge = "0.5 s", DeviceChip = "AirPods Pro", ShortcutChip = "Win+F3", Animate = true, AnimPhase = 0.65f },
      new OverlayModel { Theme = OverlayTheme.Connected, Kind = DeviceKind.Earbuds, Title = "AirPods on Windows", Subtitle = "AirPods Pro • Mic & headphones active", TimeBadge = "1.8 s", DeviceChip = "AirPods Pro", ShortcutChip = "Win+F3", ShowChips = true, HeadphonesActive = true, MicActive = true },
      new OverlayModel { Theme = OverlayTheme.Released, Kind = DeviceKind.Earbuds, Title = "AirPods • iPhone Mode", Subtitle = "Windows released • Ready for iPhone", TimeBadge = "0.7 s", DeviceChip = "AirPods Pro", ShortcutChip = "Win+F3", ShowChips = true, ReleasedChip = true }
    };
    using (var sample = ov.RenderBitmap(models[0])) {
      int cols = 2, rows = 3;
      int w = sample.Width * cols + 24;
      int h = sample.Height * rows + 24;
      using (var sheet = new Bitmap(w, h, PixelFormat.Format32bppArgb))
      using (var g = Graphics.FromImage(sheet)) {
        g.Clear(Color.FromArgb(255, 32, 38, 48));
        for (int i = 0; i < models.Length; i++) {
          int col = i % cols, row = i / cols;
          using (var card = ov.RenderBitmap(models[i])) {
            g.DrawImage(card, 12 + col * sample.Width, 12 + row * sample.Height);
          }
        }
        sheet.Save(outPath, ImageFormat.Png);
      }
    }
    ov.Dispose();
    return 0;
  }

  [STAThread]
  static int Main(string[] args) {
    EnableDpiAwareness();
    if (args.Length >= 2 && args[0] == "--render-preview") {
      return RenderPreviewSheet(args[1]);
    }

    using (var mutex = new Mutex(false, "Local\\RayBanHotkeyWinF8")) {
      bool acquired = false;
      try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
      if (!acquired) return 0;

      RayBanHotkey window = null;
      try {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        window = new RayBanHotkey();
        Application.Run();
        return 0;
      } catch (Exception ex) {
        WriteHotkeyLog("Could not register: " + ex.Message);
        return 1;
      } finally {
        if (window != null) window.Cleanup();
        try { mutex.ReleaseMutex(); } catch { }
      }
    }
  }
}
