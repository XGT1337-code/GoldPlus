#! python3
# Records short demo videos of the GoldPlus windows inside Rhino 8:
#   Rhino.exe /nosplash /runscript="_-RunPythonScript <this file>"
# Every demo builds a small scene, runs the command like a user (window and all), changes settings step by step
# with Russian captions and saves screen frames to tests/frames/<demo>/. make_videos.ps1 turns them into MP4.
import json
import math
import os
import time
import traceback

import System
import System.Drawing as SD
import Rhino
import Eto
from Rhino.Geometry import (Point3d, Vector3d, Plane, Box, BoundingBox, Interval, Sphere, Brep, LineCurve,
                            Circle, ArcCurve, PolylineCurve, RevSurface, Line, Transform, Mesh, PlaneSurface)

HERE = os.path.dirname(os.path.abspath(__file__))
FRAMES = os.path.join(HERE, "frames")
LOG = os.path.join(HERE, "demos.json")
doc = Rhino.RhinoDoc.ActiveDoc
log = []
FLAGS = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static


# ---------------- plugin access
def gp_type(name):
    for asm in System.AppDomain.CurrentDomain.GetAssemblies():
        if asm.GetName().Name == "GoldPlus":
            return asm.GetType("GoldPlus." + name)
    raise Exception("GoldPlus not loaded")


def current_window():
    t = gp_type("GoldWindow")
    w = t.GetProperty("Current", FLAGS).GetValue(None)
    if w is not None:
        return w
    for name in ("GemsDialog", "ProngDialog"):
        w = gp_type(name).GetField("Current", FLAGS).GetValue(None)
        if w is not None:
            return w
    return None


def call(w, method, *args):
    return w.GetType().GetMethod(method).Invoke(w, System.Array[System.Object](list(args)))


def set_field(caption, value):
    return lambda w: call(w, "SetField", caption, value)


def press(text):
    return lambda w: call(w, "Press", text)


def setf(cls, field, value):
    gp_type(cls).GetField(field, FLAGS).SetValue(None, value)


# ---------------- scene helpers
def clear():
    for o in list(doc.Objects):
        doc.Objects.Delete(o, True)
    doc.Objects.UnselectAll()


def layer(name, color=None):
    idx = doc.Layers.FindByFullPath(name, -1)
    if idx < 0:
        l = Rhino.DocObjects.Layer()
        l.Name = name
        if color:
            l.Color = color
        idx = doc.Layers.Add(l)
    return idx


def add(geom, name=None, layer_name=None):
    attr = doc.CreateDefaultAttributes()
    if name:
        attr.Name = name
    if layer_name:
        attr.LayerIndex = layer(layer_name)
    return doc.Objects.Add(geom, attr)


def select(*ids):
    doc.Objects.UnselectAll()
    for i in ids:
        doc.Objects.Select(i)


def gem(x, y, z, d, sx=1.0):
    pts = [Point3d(0, 0, -0.43 * d), Point3d(d / 2, 0, 0), Point3d(d / 2, 0, 0.03 * d),
           Point3d(0.28 * d, 0, 0.18 * d), Point3d(0, 0, 0.18 * d)]
    rev = RevSurface.Create(PolylineCurve(pts), Line(Point3d(0, 0, -1), Point3d(0, 0, 1)))
    b = Brep.CreateFromRevSurface(rev, False, False)
    if sx != 1.0:
        b.Transform(Transform.Scale(Plane.WorldXY, sx, 1, 1))
    b.Translate(Vector3d(x, y, z))
    return b


def band(inner, outer, width):
    # Ring band in the Front plane (finger axis = Y), like a jeweler models it
    pts = [Point3d(inner, -width / 2, 0), Point3d(outer, -width / 2, 0), Point3d(outer, width / 2, 0),
           Point3d(inner, width / 2, 0), Point3d(inner, -width / 2, 0)]
    rev = RevSurface.Create(PolylineCurve(pts), Line(Point3d(0, -1, 0), Point3d(0, 1, 0)))
    return Brep.CreateFromRevSurface(rev, False, False)


def xz_circle(r):
    return ArcCurve(Circle(Plane(Point3d.Origin, Vector3d.XAxis, Vector3d.ZAxis), r))


def view_on(ids=None, direction=Vector3d(-0.6, 1, -0.55), box=None):
    view = doc.Views.ActiveView
    for v in doc.Views:
        if v.ActiveViewport.Name == "Perspective":
            view = v
    doc.Views.ActiveView = view
    view.Maximized = True
    vp = view.ActiveViewport
    mode = Rhino.Display.DisplayModeDescription.FindByName("Shaded")
    vp.DisplayMode = mode
    vp.SetCameraDirection(direction, True)
    if box is None:
        box = BoundingBox.Empty
        for o in (doc.Objects if ids is None else [doc.Objects.FindId(i) for i in ids]):
            if o is not None:
                box.Union(o.Geometry.GetBoundingBox(True))
    if box.IsValid:
        box.Inflate(box.Diagonal.Length * 0.04)
        vp.ZoomBoundingBox(box)
        # Shift the model to the left so the window on the right does not cover it
        shift = vp.CameraX * (box.Diagonal.Length * 0.27)
        vp.SetCameraLocations(vp.CameraTarget + shift, vp.CameraLocation + shift)
    view.Redraw()


# ---------------- window capture
# Frames are taken from the windows themselves (PrintWindow), not from the screen, so another window
# in front (a chat, a game) does not end up in the video
import ctypes
from ctypes import wintypes

_user32 = ctypes.windll.user32
_user32.PrintWindow.argtypes = [wintypes.HWND, wintypes.HDC, wintypes.UINT]
_user32.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.RECT)]
PW_RENDERFULLCONTENT = 2


def window_rect(hwnd):
    r = wintypes.RECT()
    if not _user32.GetWindowRect(hwnd, ctypes.byref(r)):
        return None
    return r.left, r.top, r.right - r.left, r.bottom - r.top


def grab_window(hwnd):
    rect = window_rect(hwnd)
    if rect is None or rect[2] <= 0 or rect[3] <= 0:
        return None, None
    bmp = SD.Bitmap(rect[2], rect[3])
    g = SD.Graphics.FromImage(bmp)
    hdc = g.GetHdc()
    ok = _user32.PrintWindow(hwnd, wintypes.HDC(hdc.ToInt64()), PW_RENDERFULLCONTENT)
    g.ReleaseHdc(hdc)
    g.Dispose()
    if not ok:
        bmp.Dispose()
        return None, None
    return bmp, rect


def grab_rhino():
    # Rhino's main window with the open GoldPlus window pasted where it is on screen
    main = Rhino.RhinoApp.MainWindowHandle().ToInt64()
    bmp, rect = grab_window(main)
    if bmp is None:
        return None
    try:
        w = current_window()
        handle = 0
        if w is not None:
            handle = (w.WindowHandle if hasattr(w, "WindowHandle") else w.NativeHandle).ToInt64()
        if handle:
            sub, srect = grab_window(handle)
            if sub is not None:
                g = SD.Graphics.FromImage(bmp)
                g.DrawImage(sub, srect[0] - rect[0], srect[1] - rect[1])
                g.Dispose()
                sub.Dispose()
    except Exception:
        pass
    return bmp


# ---------------- recorder
class Recorder(object):
    def __init__(self, name, title):
        self.dir = os.path.join(FRAMES, name)
        if not os.path.isdir(self.dir):
            os.makedirs(self.dir)
        if not os.environ.get("GP_TIMING"):
            for f in os.listdir(self.dir):
                os.remove(os.path.join(self.dir, f))
        self.title = title
        self.caption = ""
        self.n = 0
        self.font = SD.Font("Segoe UI", 22, SD.FontStyle.Bold)
        self.badge = SD.Font("Segoe UI", 15, SD.FontStyle.Bold)
        self.jpg = [c for c in SD.Imaging.ImageCodecInfo.GetImageEncoders() if c.MimeType == "image/jpeg"][0]
        self.params = SD.Imaging.EncoderParameters(1)
        self.params.Param[0] = SD.Imaging.EncoderParameter(SD.Imaging.Encoder.Quality, System.Int64(88))

    def capture(self):
        # GP_TIMING=1: only measure how fast windows open, no frames
        if os.environ.get("GP_TIMING"):
            self.n += 1
            return
        bmp = grab_rhino()
        if bmp is None:
            main = Rhino.UI.RhinoEtoApp.MainWindow
            scale = main.Screen.LogicalPixelSize if main.Screen else 1.0
            b = main.Bounds
            bmp = SD.Bitmap(int(b.Width * scale), int(b.Height * scale))
            g = SD.Graphics.FromImage(bmp)
            g.CopyFromScreen(int(b.X * scale), int(b.Y * scale), 0, 0, bmp.Size)
            g.Dispose()
        w, h = bmp.Width, bmp.Height
        g = SD.Graphics.FromImage(bmp)
        g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias
        g.TextRenderingHint = SD.Text.TextRenderingHint.AntiAliasGridFit
        if getattr(self, "show_cursor", False):
            draw_cursor(g)
        # Command badge, top left
        badge = SD.Rectangle(20, 20, int(g.MeasureString(self.title, self.badge).Width) + 30, 44)
        g.FillRectangle(SD.SolidBrush(SD.Color.FromArgb(230, 232, 186, 92)), badge)
        g.DrawString(self.title, self.badge, SD.SolidBrush(SD.Color.FromArgb(40, 26, 0)), SD.PointF(badge.X + 15, badge.Y + 9))
        # Caption bar, bottom
        if self.caption:
            bar = SD.Rectangle(0, h - 110, w, 110)
            g.FillRectangle(SD.SolidBrush(SD.Color.FromArgb(205, 18, 18, 22)), bar)
            fmt = SD.StringFormat()
            fmt.Alignment = SD.StringAlignment.Center
            fmt.LineAlignment = SD.StringAlignment.Center
            g.DrawString(self.caption, self.font, SD.Brushes.White, SD.RectangleF(0, h - 110, w, 110), fmt)
        g.Dispose()
        bmp.Save(os.path.join(self.dir, "%05d.jpg" % self.n), self.jpg, self.params)
        bmp.Dispose()
        self.n += 1

    def hold(self, seconds, caption=None):
        if caption is not None:
            self.caption = caption
        if os.environ.get("GP_TIMING"):
            seconds = min(seconds, 0.2)
        end = time.time() + seconds
        while time.time() < end:
            Rhino.RhinoApp.Wait()
            doc.Views.Redraw()
            self.capture()
            System.Threading.Thread.Sleep(60)


def keys(text):
    # Types into the command line as if from the keyboard ("" = Enter)
    return lambda w: Rhino.RhinoApp.SendKeystrokes(text, True)


def run_with_window(rec, macro, steps, after=False):
    # Runs the command; while its window is open, plays the steps (seconds after it appeared, action, caption).
    # after=True: steps also continue once the window is closed (clicks typed with keys())
    state = {"t0": None, "i": 0, "moved": False, "after": after, "t_run": time.time(), "open_s": None}
    timer = Eto.Forms.UITimer()
    timer.Interval = 0.1

    def tick(sender, e):
        try:
            w = current_window()
            if w is None and state["t0"] is not None and state.get("after"):
                # Window closed: keep playing the remaining steps against the command line
                el = time.time() - state["t0"]
                while state["i"] < len(steps) and steps[state["i"]][0] <= el:
                    _, action, caption = steps[state["i"]]
                    if caption:
                        rec.caption = caption
                    if action:
                        action(None)
                    state["i"] += 1
            if w is not None:
                if not state["moved"]:
                    main = Rhino.UI.RhinoEtoApp.MainWindow
                    if hasattr(w, "Place"):
                        w.Place(int(main.Bounds.Right - w.WindowWidth - 40), int(main.Bounds.Y + 150))
                    else:
                        w.Location = Eto.Drawing.Point(int(main.Bounds.Right - w.Width - 40), int(main.Bounds.Y + 150))
                    state["moved"] = True
                if state["t0"] is None:
                    state["t0"] = time.time()
                    # How long the window took to appear after the command started
                    state["open_s"] = round(state["t0"] - state["t_run"], 2)
                el = time.time() - state["t0"]
                while state["i"] < len(steps) and steps[state["i"]][0] <= el:
                    _, action, caption = steps[state["i"]]
                    if caption:
                        rec.caption = caption
                    if action:
                        action(w)
                    state["i"] += 1
            rec.capture()
        except Exception:
            log.append({"tick_error": traceback.format_exc()})
    timer.Elapsed += tick
    timer.Start()
    Rhino.RhinoApp.ClearCommandHistoryWindow()
    errors = []

    def first_chance(sender, e):
        if len(errors) < 6:
            errors.append(str(e.Exception.GetType().Name) + ": " + str(e.Exception.Message)[:200] + " @ " + str(System.Diagnostics.StackTrace(1, False))[:1500])
    fc = System.EventHandler[System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs](first_chance)
    System.AppDomain.CurrentDomain.FirstChanceException += fc
    try:
        state["t_run"] = time.time()
        ok = Rhino.RhinoApp.RunScript(macro, True)
        # Live windows stay open after the command has ended: keep filming until the window is closed
        end = time.time() + 60
        while current_window() is not None and time.time() < end:
            Rhino.RhinoApp.Wait()
            System.Threading.Thread.Sleep(30)
    finally:
        timer.Stop()
        System.AppDomain.CurrentDomain.FirstChanceException -= fc
    log.append({"macro": macro, "ok": bool(ok), "window_seen": state["t0"] is not None, "open_s": state["open_s"], "errors": errors,
                "history": (Rhino.RhinoApp.CommandHistoryWindowText or "")[-800:]})


# ---------------- real mouse (for commands edited by dragging in the viewport)
_user32.SetCursorPos.argtypes = [ctypes.c_int, ctypes.c_int]
_user32.SetForegroundWindow.argtypes = [wintypes.HWND]
_user32.ShowWindow.argtypes = [wintypes.HWND, ctypes.c_int]
_user32.BringWindowToTop.argtypes = [wintypes.HWND]
MOUSE_MOVE, LEFT_DOWN, LEFT_UP = 0x0001, 0x0002, 0x0004
_arrow = None


def cursor_pos():
    p = wintypes.POINT()
    _user32.GetCursorPos(ctypes.byref(p))
    return p.x, p.y


def draw_cursor(g):
    # Arrow where the mouse is, so a drag can be seen in the video
    global _arrow
    rect = window_rect(Rhino.RhinoApp.MainWindowHandle().ToInt64())
    if rect is None:
        return
    x, y = cursor_pos()
    x -= rect[0]
    y -= rect[1]
    pts = [(0, 0), (0, 26), (7, 20), (12, 31), (17, 29), (12, 18), (21, 18)]
    poly = System.Array[SD.PointF]([SD.PointF(x + a, y + b) for a, b in pts])
    g.FillPolygon(SD.Brushes.White, poly)
    g.DrawPolygon(SD.Pens.Black, poly)


_user32.WindowFromPoint.argtypes = [wintypes.POINT]
_user32.WindowFromPoint.restype = wintypes.HWND
_user32.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]


def bring_rhino_front():
    # Windows lets a background app take the front only right after a key press: tap Alt first
    hwnd = Rhino.RhinoApp.MainWindowHandle().ToInt64()
    _user32.keybd_event(0x12, 0, 0, 0)
    _user32.keybd_event(0x12, 0, 2, 0)
    _user32.ShowWindow(hwnd, 5)
    _user32.BringWindowToTop(hwnd)
    _user32.SetForegroundWindow(hwnd)
    for _ in range(10):
        Rhino.RhinoApp.Wait()
        System.Threading.Thread.Sleep(50)


def over_rhino(at):
    hwnd = _user32.WindowFromPoint(wintypes.POINT(int(at[0]), int(at[1])))
    pid = wintypes.DWORD()
    _user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value == System.Diagnostics.Process.GetCurrentProcess().Id


def to_screen(pt):
    vp = doc.Views.ActiveView.ActiveViewport
    c = vp.ClientToScreen(vp.WorldToClient(pt))
    return int(round(c.X)), int(round(c.Y))


def drag_ops(start, end, steps=22):
    # Press at start, move with the button held, let go at end
    ops = [("move", start), ("down", start)]
    for i in range(1, steps + 1):
        t = float(i) / steps
        ops.append(("move", (start[0] + (end[0] - start[0]) * t, start[1] + (end[1] - start[1]) * t)))
    ops += [("move", end), ("up", end), ("wait", None), ("wait", None)]
    return ops


def run_with_drags(rec, macro, steps):
    # Runs a command that is edited with the mouse; steps = (caption, fn) where fn() gives mouse ops.
    # Every tick does one op and saves a frame
    state = {"i": 0, "ops": [], "done": False}
    timer = Eto.Forms.UITimer()
    timer.Interval = 0.05
    bring_rhino_front()

    def tick(sender, e):
        try:
            if not state["ops"]:
                if state["i"] >= len(steps):
                    if not state["done"]:
                        state["done"] = True
                        # Enter ends the command; only while it runs (an extra Enter would repeat it)
                        if Rhino.Commands.Command.InCommand():
                            Rhino.RhinoApp.SendKeystrokes("", True)
                    return
                caption, fn = steps[state["i"]]
                state["i"] += 1
                if caption:
                    rec.caption = caption
                state["ops"] = list(fn()) if fn else [("wait", None)] * 20
            op, at = state["ops"].pop(0)
            if at is not None:
                _user32.SetCursorPos(int(at[0]), int(at[1]))
            if op == "move":
                _user32.mouse_event(MOUSE_MOVE, 0, 0, 0, 0)
            elif op == "down":
                # Click only into Rhino: if anything else is under the cursor, stop the drags
                if not over_rhino(at):
                    log.append({"drag_skipped": "not Rhino under the cursor", "at": list(at)})
                    state["ops"] = []
                    state["i"] = len(steps)
                    return
                _user32.mouse_event(LEFT_DOWN, 0, 0, 0, 0)
            elif op == "up":
                _user32.mouse_event(LEFT_UP, 0, 0, 0, 0)
            rec.capture()
        except Exception:
            log.append({"tick_error": traceback.format_exc()})
            state["ops"] = []
    timer.Elapsed += tick
    rec.show_cursor = True
    timer.Start()
    Rhino.RhinoApp.ClearCommandHistoryWindow()
    try:
        ok = Rhino.RhinoApp.RunScript(macro, True)
    finally:
        timer.Stop()
        rec.show_cursor = False
    log.append({"macro": macro, "ok": bool(ok), "history": (Rhino.RhinoApp.CommandHistoryWindowText or "")[-800:]})


def rget(o, name):
    t = o.GetType()
    f = t.GetField(name)
    return f.GetValue(o) if f is not None else t.GetProperty(name).GetValue(o)


def rcall(o, name, *args):
    return o.GetType().GetMethod(name).Invoke(o, System.Array[System.Object](list(args)) if args else None)


def demo(name, title, fn):
    clear()
    entry = {"demo": name}
    t0 = time.time()
    try:
        rec = Recorder(name, title)
        fn(rec)
        entry["frames"] = rec.n
        entry["seconds"] = time.time() - t0
    except Exception:
        entry["error"] = traceback.format_exc()
    log.append(entry)
    with open(LOG, "w", encoding="utf-8") as f:
        json.dump(log, f, ensure_ascii=False, indent=2)


# ---------------- demos
def d_ring_size(rec):
    view_on(None)
    rec.hold(1.2, "Размер кольца: кнопка GP_RingSize")
    run_with_window(rec, "_GP_RingSize _Enter", [
        (0.3, None, "Окно: система размеров и размер — окружность видна сразу"),
        (2.0, set_field("Система", 2), "Переключаем на US — диаметр не меняется"),
        (3.8, set_field("Размер", 7.5), "Ставим US 7.5"),
        (5.4, set_field("Размер", 9.0), "US 9 — окружность растёт прямо в модели"),
        (7.0, set_field("Система", 0), "Обратно в RU — видно диаметр в мм"),
        (8.8, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    view_on(None)
    rec.hold(2.0, "Готово: окружность нужного размера")


def d_cathedral(rec):
    ring_box = BoundingBox(Point3d(-13, -4, -13), Point3d(13, 4, 16))
    view_on(None, Vector3d(-0.6, 1, -0.35), ring_box)
    rec.hold(1.0, "Шинка «кафедрал»: GP_SideCathedralRing")
    run_with_window(rec, "_GP_SideCathedralRing", [
        (0.3, set_field("Подъём плеч, мм", 0.0), "Ровная шинка без подъёма"),
        (2.0, set_field("Подъём плеч, мм", 2.5), "Поднимаем плечи к касте"),
        (3.6, set_field("Подъём плеч, мм", 4.5), "Ещё выше"),
        (5.2, set_field("Разрыв сверху под касту, °", 50.0), "Шире разрыв под касту"),
        (6.8, set_field("Ширина вверху", 3.4), "Шире вверху"),
        (8.4, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    # Dense lofted surfaces draw many isocurves; hide them so the shank reads as a solid in the video
    for o in list(doc.Objects):
        a = o.Attributes.Duplicate()
        a.WireDensity = -1
        doc.Objects.ModifyAttributes(o, a, True)
    view_on(None, Vector3d(-0.6, 1, -0.35), ring_box)
    rec.hold(2.0, "Готово: шинка в модели")


def d_ring_profile(rec):
    ring_box = BoundingBox(Point3d(-13, -4, -13), Point3d(13, 4, 13))
    view_on(None, Vector3d(-0.6, 1, -0.35), ring_box)
    rec.hold(1.0, "Шинка по профилю: GP_RingProfile")
    run_with_window(rec, "_GP_RingProfile", [
        (0.3, set_field("Профиль", 0), "126 профилей: выбираем сечение плиткой"),
        (2.0, set_field("Профиль", 7), "Плоский"),
        (3.4, set_field("Профиль", 14), "Нож"),
        (4.8, set_field("Профиль", 33), "Канал под дорожку камней"),
        (6.2, set_field("Профиль", 43), "Шестигранник"),
        (7.6, set_field("Профиль", 4), "Подушка"),
        (9.0, set_field("Внутри", 2), "Внутри: комфорт+ (удобно носить)"),
        (10.6, set_field("Ширина", 5.0), "Шире: 5 мм — вес считается сразу"),
        (12.2, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    # The revolved section draws many isocurves; hide them so the shank reads as a solid in the video
    for o in list(doc.Objects):
        a = o.Attributes.Duplicate()
        a.WireDensity = -1
        doc.Objects.ModifyAttributes(o, a, True)
    view_on(None, Vector3d(-0.6, 1, -0.35), ring_box)
    rec.hold(2.0, "Готово: шинка в модели")


def marks(rec, pts, caption, step=0.7):
    # Numbered dots where the user would click, shown one by one
    ids = []
    rec.caption = caption
    for i, pt in enumerate(pts):
        ids.append(doc.Objects.AddTextDot(str(i + 1), pt))
        rec.hold(step)
    return ids


def unmark(ids):
    for i in ids:
        doc.Objects.Delete(i, True)
    doc.Views.Redraw()


def run_plain(macro):
    Rhino.RhinoApp.ClearCommandHistoryWindow()
    ok = Rhino.RhinoApp.RunScript(macro, True)
    log.append({"macro": macro, "ok": bool(ok), "history": (Rhino.RhinoApp.CommandHistoryWindowText or "")[-600:]})


def bump_z(x, y, size=12, height=3.0):
    return height * math.exp(-(x * x + y * y) / (size * 3.0))


def d_thickness_at(rec):
    # One part: a 2 mm block with a 0.5 mm plate sticking out
    shape = Brep.CreateBooleanUnion([Box(BoundingBox(Point3d(-8, -3, 0), Point3d(0, 3, 2))).ToBrep(),
                                     Box(BoundingBox(Point3d(0, -3, 0), Point3d(9, 3, 0.5))).ToBrep()], 0.01)[0]
    thick = add(shape, name="th_part")
    view_on([thick], Vector3d(-0.5, 1, -0.7))
    rec.hold(1.0, "Толщина в точке: GP_ThicknessAt")
    pts = [Point3d(-4, 0, 2), Point3d(4, 0, 0.5), Point3d(7, -1, 0.5)]
    ids = marks(rec, pts, "Выбираем деталь и кликаем по поверхности — в каждой точке число в мм")
    unmark(ids)
    select(thick)
    run_plain("_-GP_ThicknessAt _MinThickness=0.8 " + " ".join("%g,%g,%g" % (p.X, p.Y, p.Z) for p in pts) + " _Enter")
    doc.Objects.UnselectAll()
    rec.hold(2.6, "2 мм — норма, 0.5 мм — красным: тоньше минимума 0.8")


def d_closest_distance(rec):
    stone = add(gem(0, 0, 3, 3.0), name="cd_gem", layer_name="Gems")
    prong = add(Brep.CreatePipe(LineCurve(Point3d(2.2, 0, -1), Point3d(2.2, 0, 4)), 0.45, False, Rhino.Geometry.PipeCapMode.Round, True, 0.001, 0.01)[0], name="cd_prong")
    view_on([stone, prong], Vector3d(-0.3, 1, -0.4))
    rec.hold(1.2, "Минимальное расстояние: GP_ClosestDistance")
    rec.hold(1.4, "Выбираем камень и крапан")
    select(stone, prong)
    rec.hold(0.8)
    run_plain("_-GP_ClosestDistance")
    doc.Objects.UnselectAll()
    rec.hold(2.8, "Линия и число в мм — сколько металла до камня")


def d_smart_curve(rec):
    view_on(None, Vector3d(0, 0.01, -1), BoundingBox(Point3d(-14, -9, 0), Point3d(14, 9, 0)))
    rec.hold(1.0, "Умная кривая: GP_SmartCurve")
    pts = [Point3d(-11, -4, 0), Point3d(-5, 5, 0), Point3d(1, -3, 0), Point3d(6, 6, 0), Point3d(11, -2, 0)]
    ids = marks(rec, pts, "Кликаем точки — плавная кривая идёт через каждую")
    unmark(ids)
    run_plain("_-GP_SmartCurve " + " ".join("%g,%g,%g" % (p.X, p.Y, p.Z) for p in pts) + " _Enter")
    rec.hold(2.4, "Готово: гладкая кривая точно через точки (Undo в команде убирает последнюю)")


def d_smart_curve_on_object(rec):
    bump_mesh("sc_obj", 12, 4.0)
    view_on(None, Vector3d(-0.4, 1, -0.6))
    rec.hold(1.0, "Кривая по объекту: GP_SmartCurveOnObject")
    xy = [(-8, -3), (-4, 4), (0, -2), (4, 5), (8, -1)]
    pts = [Point3d(x, y, bump_z(x, y, 12, 4.0)) for x, y in xy]
    ids = marks(rec, pts, "Выбираем объект и кликаем — точки прилипают к поверхности")
    unmark(ids)
    before = set(o.Id for o in doc.Objects)
    run_plain("_-GP_SmartCurveOnObject _-SelName sc_obj " + " ".join("%g,%g,%g" % (p.X, p.Y, p.Z) for p in pts) + " _Enter")
    # A thin dark line is lost on the mesh wires: show the new curve red and selected
    for o in doc.Objects:
        if o.Id not in before and isinstance(o.Geometry, Rhino.Geometry.Curve):
            a = o.Attributes.Duplicate()
            a.ColorSource = Rhino.DocObjects.ObjectColorSource.ColorFromObject
            a.ObjectColor = System.Drawing.Color.FromArgb(230, 30, 30)
            doc.Objects.ModifyAttributes(o, a, True)
            doc.Objects.Select(o.Id)
    doc.Views.Redraw()
    rec.hold(2.6, "Кривая лежит на объекте — по ней можно ставить камни или делать жгут")


def d_select_same_gems(rec):
    sizes = [2.0, 3.0, 2.0, 2.5, 3.0, 2.0, 2.5, 3.0]
    ids = []
    for i, d in enumerate(sizes):
        ids.append(add(gem(i * 4 - 14, 0, 0, d), name="sg_%d" % i, layer_name="Gems"))
    view_on(ids, Vector3d(-0.3, 1, -0.9))
    rec.hold(1.0, "Выбрать камни того же размера: GP_SelectSameGems")
    rec.hold(1.4, "Кликаем один камень 3 мм как образец")
    run_plain("_-GP_SelectSameGems _-SelName sg_1")
    rec.hold(2.8, "Выделены все камни 3 мм — можно сразу заменить, удалить или перекрасить")


def plates():
    a = add(Box(BoundingBox(Point3d(0, 0, 0), Point3d(16, 6, 1))).ToBrep(), name="sp_a")
    b = add(Box(BoundingBox(Point3d(0, 0, 5), Point3d(16, 6, 6))).ToBrep(), name="sp_b")
    return a, b


def d_support(rec):
    a, b = plates()
    view_on([a, b], Vector3d(-0.6, 1, -0.35))
    rec.hold(1.0, "Опоры для литья и печати: GP_Support")
    ids = marks(rec, [Point3d(4, 3, 1), Point3d(4, 3, 5)], "Перемычка: две точки на соседних деталях")
    unmark(ids)
    # Middle handle of a 0.35 bow between (4,3,1) and (4,3,5) bulging along X sits at (5.4, 3, 3)
    run_with_window(rec, "_GP_Support _-SelName sp_a _-SelName sp_b _Enter 4,3,1 4,3,5", [
        (0.3, set_field("Тип", 0), "Окно: перемычка или штырь"),
        (1.6, set_field("Толщина опоры", 0.8), "Толщина 0.8 мм"),
        (2.8, set_field("Изгиб перемычки (0 — прямая)", 0.35), "Изгиб — перемычка выгнута дугой"),
        (4.2, press("ДАЛЕЕ"), "ДАЛЕЕ"),
        (5.4, None, "Перемычка фиолетовая — её можно гнуть ручками: красные — концы, зелёные — изгиб"),
        (7.4, keys("5.4,3,3"), "Берём среднюю ручку"),
        (8.8, keys("8.5,3,3"), "Ведём — перемычка гнётся"),
        (10.4, keys("4,3,5"), "Берём красный конец"),
        (11.8, keys("2,4.5,5"), "Конец скользит по поверхности детали"),
        (13.4, keys(""), "Enter — опора готова"),
        (14.6, keys(""), None),
    ], after=True)
    rec.hold(1.6, "Перемычка встала — концы утоплены в металл")
    idx = doc.Layers.FindByFullPath("GP_Supports", -1)
    boxes = [o.Geometry.GetBoundingBox(True) for o in doc.Objects if o.Attributes.LayerIndex == idx]
    log.append({"support_boxes": [[round(b.Min.X, 2), round(b.Max.X, 2), round(b.Min.Y, 2), round(b.Max.Y, 2)] for b in boxes]})
    ids = marks(rec, [Point3d(12, 3, 1), Point3d(12, 3, 5)], "Ещё одна — опоры ставятся подряд")
    unmark(ids)
    run_plain("_-GP_Support _-SelName sp_a _-SelName sp_b _Enter _Mode=Bridge 12,3,1 12,3,5 _Enter")
    rec.hold(1.2)
    ids = marks(rec, [Point3d(8, 3, 6)], "Штырь: одна точка — растёт по нормали")
    unmark(ids)
    run_plain("_-GP_Support _-SelName sp_a _-SelName sp_b _Enter _Mode=Prong _Length=2 8,3,6 _Enter")
    rec.hold(2.4, "Готово: опоры на слое GP_Supports")


def d_sprue(rec):
    ring = add(band(8.5, 10.0, 2.6), name="sr_ring")
    view_on(None, Vector3d(-0.6, 1, -0.25), BoundingBox(Point3d(-12, -4, -26), Point3d(12, 4, 11)))
    rec.hold(1.0, "Литники: GP_Sprue")
    a = math.radians(32)
    pts = [Point3d(10 * math.sin(a), 0, -10 * math.cos(a)), Point3d(-10 * math.sin(a), 0, -10 * math.cos(a))]
    run_with_window(rec, "_GP_Sprue _-SelName sr_ring _Enter " + " ".join("%g,%g,%g" % (p.X, p.Y, p.Z) for p in pts) + " _Enter", [
        (0.3, None, "Окно: толщина литника у детали и у ствола"),
        (1.6, set_field("Толщина у детали", 1.3), "У детали 1.3 мм"),
        (2.8, set_field("Толщина ствола", 4.0), "Ствол 4 мм"),
        (4.0, press("ДАЛЕЕ"), "Дальше кликаем точки подвода на детали"),
    ])
    rec.hold(2.8, "Литники сходятся в ствол под кольцом — одно тело, слой GP_Sprues")


def d_gem_cutter(rec):
    plate = add(Box(BoundingBox(Point3d(-10, -3, -2.4), Point3d(10, 3, 0))).ToBrep(), name="gc_plate")
    gems = [add(gem(x, 0, 0, d), name="gc_%d" % i, layer_name="Gems") for i, (x, d) in enumerate(((-6, 3.0), (0, 3.6), (6, 3.0)))]
    view_on([plate] + gems, Vector3d(-0.4, 1, -0.55))
    rec.hold(1.0, "Каттеры под камни: GP_GemCutter")
    run_with_window(rec, "_GP_GemCutter _-SelName gc_0 _-SelName gc_1 _-SelName gc_2 _Enter", [
        (0.3, None, "Окно: каттеры видны сразу под каждым камнем"),
        (1.8, set_field("Угол павильона, °", 48.0), "Угол павильона 48°"),
        (3.2, set_field("Ширина (доля от камня)", 0.4), "Отверстие снизу уже"),
        (4.6, set_field("Высота над рундистом, мм", 2.0), "Место над камнем 2 мм"),
        (6.0, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(1.4, "Каттеры на слое GP_Cutters")
    idx = doc.Layers.FindByFullPath("GP_Cutters", -1)
    cutters = [o for o in doc.Objects if o.Attributes.LayerIndex == idx]
    diff = Brep.CreateBooleanDifference([doc.Objects.FindId(plate).Geometry], [c.Geometry for c in cutters], 0.001)
    if diff:
        doc.Objects.Replace(plate, diff[0])
        for c in cutters:
            doc.Objects.Delete(c, True)
        for g in gems:
            doc.Objects.Hide(g, True)
        doc.Views.Redraw()
        rec.hold(2.2, "Вычитаем из металла — готовые гнёзда с отверстиями")
        for g in gems:
            doc.Objects.Show(g, True)
        doc.Views.Redraw()
        rec.hold(2.0, "Камни садятся в гнёзда")


def d_bezel(rec):
    stones = [add(gem(-5, 0, 0, 4.0), name="bz_0", layer_name="Gems"), add(gem(5, 0, 0, 3.6, 1.4), name="bz_1", layer_name="Gems")]
    view_on(stones, Vector3d(-0.4, 1, -0.5), BoundingBox(Point3d(-9, -4, -3), Point3d(9, 4, 2)))
    rec.hold(1.0, "Обхват под камень: GP_Bezel")
    run_with_window(rec, "_GP_Bezel _-SelName bz_0 _-SelName bz_1 _Enter", [
        (0.3, None, "Окно: обхват повторяет форму рундиста — круг и овал"),
        (1.8, set_field("Толщина стенки", 0.7), "Стенка 0.7 мм"),
        (3.2, set_field("Сужение книзу (0 — прямой)", 0.3), "Сужение книзу — конический обхват"),
        (4.6, set_field("Высота над рундистом", 1.0), "Высота над рундистом 1 мм"),
        (6.0, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.6, "Готово: обхваты с полочкой под камень")


def d_prongs_in_line(rec):
    plate = add(Box(BoundingBox(Point3d(-3.5, -3.5, -2.4), Point3d(23.3, 3.5, -1.4))).ToBrep())
    gems = [add(gem(i * 3.3, 0, 0, 3.0), name="pl_%d" % i, layer_name="Gems") for i in range(5)]
    view_on(gems[:3], Vector3d(-0.3, 1, -1.1))
    # Fixed start values, so the drags below always land the same way
    t = gp_type("ProngsInLine")
    for name, v in (("Dia", 0.8), ("Height", 0.5), ("Depth", 1.0), ("Grip", 0.15), ("EndAngle", 40.0), ("Double", False),
                    ("Head", 0), ("Rail", False), ("BothSides", True), ("Ends", True), ("EndCount", 2), ("Seat", False), ("Union", False)):
        t.GetField(name, FLAGS).SetValue(None, v)
    rec.hold(1.0, "Крапаны в линию: GP_ProngsInLine")
    rec.hold(1.0, "Выбираем ряд камней")
    edit = lambda: gp_type("GP_ProngsInLine").GetField("Current", FLAGS).GetValue(None)
    keep = {}

    def spot(e):
        # The first prong between stones 1 and 2 (it stands on the +Y side)
        return [s for s in rcall(e, "Spots") if rget(s, "Index") == 0][0]

    def move_out():
        e = edit()
        s = spot(e)
        p = rget(s, "P")
        keep["p"] = p
        out = rcall(e, "Outward", s)
        return drag_ops(to_screen(p), to_screen(p + out * 0.9))

    def move_back():
        e = edit()
        s = spot(e)
        keep["moved_mm"] = round(rget(s, "P").DistanceTo(keep["p"]), 3)
        keep["dia_after_move"] = t.GetField("Dia", FLAGS).GetValue(None)
        return drag_ops(to_screen(rget(s, "P")), to_screen(keep["p"]))

    def thicker():
        e = edit()
        s = spot(e)
        h = rcall(e, "DiaHandle", s)
        return drag_ops(to_screen(h), to_screen(rget(s, "P") + rcall(e, "Outward", s) * (0.55 + 0.6)))

    def taller():
        e = edit()
        s = spot(e)
        h = rcall(e, "HeightHandle", s)
        return drag_ops(to_screen(h), to_screen(rget(s, "P") + rget(s, "Up") * (0.9 + 0.6)))

    def panel_set(caption, value):
        def fn():
            w = current_window()
            if w is not None:
                call(w, "SetField", caption, value)
            return [("wait", None)] * 26
        return fn

    def press_panel(text):
        def fn():
            w = current_window()
            if w is not None:
                call(w, "Press", text)
            return [("wait", None)] * 4
        return fn

    run_with_drags(rec, "_GP_ProngsInLine " + " ".join("_-SelName pl_%d" % i for i in range(5)) + " _Enter", [
        ("Окна нет: крапаны сразу стоят на камнях, у каждого жёлтая точка", None),
        ("Зажали жёлтую точку и тянем: крапан едет, захват красный — почти не держит", move_out),
        ("Тянем обратно: захват синий — держит оба камня", move_back),
        ("Синяя точка — толщина всех крапанов", thicker),
        ("Зелёная точка — высота над камнем", taller),
        ("Справа панель: «Двойные» — у каждого камня свои крапаны с обеих сторон", panel_set("Крапаны между камнями", 1)),
        ("Головка «Шарик»", panel_set("Головка", 1)),
        ("Нижняя планка соединяет крапаны снизу", panel_set("Нижняя планка (соединить крапаны снизу)", True)),
        ("Захват видно у всех крапанов", panel_set("Показывать захват у всех крапанов", True)),
        ("СОЗДАТЬ — крапаны готовы", press_panel("СОЗДАТЬ")),
    ])
    prongs = [o for o in doc.Objects if doc.Layers[o.Attributes.LayerIndex].Name == "Prongs"]
    sizes = sorted(set(round(o.Geometry.GetBoundingBox(True).Diagonal.X, 2) for o in prongs))
    log.append({"prongs_in_line": len(prongs), "dia_sizes": sizes, "moved_mm": keep.get("moved_mm"),
                "dia_after_move": keep.get("dia_after_move"),
                "dia": t.GetField("Dia", FLAGS).GetValue(None), "height": t.GetField("Height", FLAGS).GetValue(None)})
    rec.hold(2.4, "Готово: крапаны на слое Prongs")


def d_gems_on_curve(rec):
    ring = add(band(8.5, 10.0, 2.6), layer_name="Metal")
    path = add(xz_circle(10.0), name="gems_path")
    view_on([ring])
    rec.hold(1.2, "Камни по кривой: выбираем кривую на шинке → GP_GemsOnCurve")
    setf("GP_GemsOnCurve", "s_settings", System.Activator.CreateInstance(gp_type("GemsSettings"), True))
    select(path)
    run_with_window(rec, "_GP_GemsOnCurve _Enter", [
        (0.3, None, "Окно: огранка, размер, зазор — камни видны сразу"),
        (1.8, set_field("Огранка", 1), "Овал"),
        (3.0, set_field("Огранка", 3), "Маркиз"),
        (4.2, set_field("Огранка", 0), "Круг"),
        (5.4, set_field("Размер", 2.0), "Размер 2 мм — камней меньше"),
        (6.8, set_field("Размер 2", 1.2), "«Размер 2»: плавный переход к мелким"),
        (8.4, set_field("Крапаны", True), "Крапаны между камнями"),
        (10.0, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.2, "Готово: камни — блоки на слое Gems, крапана — Prongs")


def d_prong_builder(rec):
    stone = add(gem(0, 0, 0, 6, 1.4), layer_name="Gems")
    view_on([stone], Vector3d(-0.5, 0.8, -0.7))
    rec.hold(1.2, "Крапаны: выбираем овальный камень → GP_ProngBuilder")
    select(stone)
    run_with_window(rec, "_GP_ProngBuilder", [
        (0.3, press("Классика ×4"), "Пресет «Классика ×4»"),
        (2.0, press("Грузинская ×12"), "Пресет «Грузинская ×12» — 12 крапанов на овале"),
        (3.8, set_field("Количество", 8), "Количество: 8"),
        (5.2, set_field("Количество", 16), "Количество: 16 — сколько угодно, до 64"),
        (6.8, set_field("Кончик", 1), "Кончик: острый коготь"),
        (8.2, set_field("Количество", 12), "Обратно 12"),
        (9.6, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(1.5, "Готово: крапаны связаны с камнем")
    prong = [o for o in doc.Objects if o.Attributes.GetUserString("GoldPlus.Command") == "GP_ProngBuilder"][0]
    select(prong.Id)
    rec.hold(1.2, "Через неделю: кликаем по крапану → GP_Edit")
    run_with_window(rec, "_GP_Edit", [
        (0.3, None, "Открылось то же окно с теми же настройками"),
        (2.0, set_field("Количество", 6), "Меняем 12 → 6"),
        (3.8, press("СОЗДАТЬ"), "СОЗДАТЬ — крапаны перестроены"),
    ])
    rec.hold(1.4)
    select(stone)
    Rhino.RhinoApp.RunScript("_-Scale 0,0,0 1.3", False)
    doc.Objects.UnselectAll()
    rec.hold(2.2, "Увеличили камень — крапаны сами подстроились (History)")


def d_chain(rec):
    path = add(ArcCurve(Circle(Plane.WorldXY, 18)))
    view_on([path], Vector3d(-0.5, 1, -0.8))
    rec.hold(1.0, "Цепочка по кривой: GP_ChainBuilder")
    select(path)
    run_with_window(rec, "_GP_ChainBuilder", [
        (0.3, set_field("Длина звена", 6.0), "Звенья видно сразу"),
        (2.0, set_field("Длина звена", 4.0), "Звено короче — звеньев больше"),
        (2.8, set_field("Ширина звена", 2.8), "Ширина звена"),
        (3.6, set_field("Толщина проволоки", 0.8), "Проволока тоньше"),
        (5.2, set_field("Поворот каждого следующего звена, °", 45.0), "Поворот 45° — «верёвочка»"),
        (6.8, set_field("Поворот каждого следующего звена, °", 90.0), "90° — классическая цепь"),
        (8.4, press("СОЗДАТЬ"), "СОЗДАТЬ — вес в окне посчитан"),
    ])
    rec.hold(2.0, "Готово: цепочка из блоков-звеньев")


def d_gem_collision(rec):
    ids = [add(gem(x, 0, 0, 2), layer_name="Gems") for x in (0, 2.05, 4.02, 6.25, 8.2)]
    view_on(ids, Vector3d(-0.2, 0.6, -1))
    rec.hold(1.0, "Проверка камней: GP_GemCollision")
    select(*ids)
    run_with_window(rec, "_GP_GemCollision", [
        (0.3, set_field("Зазор между камнями не меньше, мм", 0.0), "Зазор 0 — красным только налезающие"),
        (2.2, set_field("Зазор между камнями не меньше, мм", 0.1), "Минимум 0.1 мм — добавились близкие"),
        (4.0, set_field("Зазор между камнями не меньше, мм", 0.3), "0.3 мм — строже"),
        (5.8, press("ОТМЕТИТЬ"), "ОТМЕТИТЬ — отметки на слое GP_GemCheck"),
    ])
    rec.hold(2.0, "Проблемные камни выделены, зазоры подписаны")


def d_scatter(rec):
    surface = add(PlaneSurface(Plane.WorldXY, Interval(-12, 12), Interval(-12, 12)), name="scat_tgt")
    src = add(gem(30, 0, 0.43, 1.6), layer_name="Gems")
    view_on([surface, src], Vector3d(-0.4, 1, -0.9))
    rec.hold(1.0, "Раскидать по поверхности: GP_Scatter")
    select(src)
    run_with_window(rec, "_GP_Scatter _-SelName scat_tgt _Enter", [
        (0.3, set_field("Количество копий", 30), "30 копий"),
        (2.0, set_field("Количество копий", 120), "120 копий"),
        (3.6, set_field("Мин. расстояние между ними, мм", 1.8), "Не ближе 1.8 мм"),
        (5.2, press("🎲  Перемешать"), "Перемешать"),
        (6.6, set_field("Масштаб от", 0.6), "Разные размеры"),
        (8.2, press("РАСКИДАТЬ"), "РАСКИДАТЬ"),
    ])
    rec.hold(2.0, "Готово")


def d_thin_spots(rec):
    thick = add(Box(BoundingBox(Point3d(-8, -3, 0), Point3d(0, 3, 3))).ToBrep())
    thin = add(Box(BoundingBox(Point3d(0, -3, 0), Point3d(10, 3, 0.45))).ToBrep())
    view_on([thick, thin], Vector3d(-0.5, 1, -0.7))
    rec.hold(1.0, "Тонкие места перед литьём: GP_ThinSpots")
    select(thick, thin)
    run_with_window(rec, "_GP_ThinSpots", [
        (0.3, set_field("Тоньше чем, мм", 0.6), "Порог 0.6 мм"),
        (1.6, press("Предпросмотр"), "Предпросмотр — тонкое загорается красным"),
        (4.0, set_field("Тоньше чем, мм", 0.4), "Порог 0.4 мм — пластина 0.45 уже в норме"),
        (5.2, press("Предпросмотр"), "Предпросмотр"),
        (7.2, set_field("Тоньше чем, мм", 0.6), "Обратно 0.6"),
        (8.4, press("ОТМЕТИТЬ"), "ОТМЕТИТЬ — точки на слое GP_ThinSpots"),
    ])
    rec.hold(2.0, "Готово")


def d_metal_weight(rec):
    ring = add(band(8.5, 10.0, 2.6))
    view_on([ring])
    rec.hold(1.0, "Вес металла: выбираем шинку → GP_MetalWeight")
    select(ring)
    run_with_window(rec, "_GP_MetalWeight", [
        (0.3, None, "Вес сразу во всех сплавах"),
        (4.0, press("Закрыть"), ""),
    ])
    rec.hold(1.0)


def d_engrave(rec):
    ring = add(band(8.5, 10.0, 3.0), name="engr_ring")
    path = add(xz_circle(8.5), name="engr_path")
    view_on([ring], Vector3d(0.12, 1, 0.42), BoundingBox(Point3d(-6, -4, 4), Point3d(6, 4, 11)))
    rec.hold(1.0, "Гравировка внутри кольца: GP_RingEngrave")
    select(ring)
    run_with_window(rec, "_GP_RingEngrave _-SelName engr_path 0,0,8.5", [
        (0.3, set_field("Текст", "ALINA"), "Пишем текст — буквы гнутся по кольцу"),
        (2.2, set_field("Высота букв", 1.8), "Выше буквы"),
        (3.8, set_field("Тип", 1), "Рельеф вместо гравировки"),
        (5.4, set_field("Тип", 0), "Обратно гравировка"),
        (7.0, set_field("Перевернуть надпись (Reverse)", True), "Вверх ногами? Галочка «Перевернуть» — и читается"),
        (9.0, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.0, "Готово")


def d_flow_mesh(rec):
    src = Mesh.CreateFromPlane(Plane.WorldXY, Interval(-10, 10), Interval(-10, 10), 30, 30)
    dst = src.DuplicateMesh()
    for i in range(dst.Vertices.Count):
        v = dst.Vertices[i]
        dst.Vertices.SetVertex(i, v.X, v.Y, 4.0 * math.exp(-(v.X * v.X + v.Y * v.Y) / 40.0))
    dst.Normals.ComputeNormals()
    dst.Translate(Vector3d(26, 0, 0))
    a = add(src, name="fm_src")
    b = add(dst, name="fm_dst")
    gems = [add(gem(x, y, 0.4, 1.8), layer_name="Gems") for x, y in ((-4, 0), (0, 0), (4, 0), (0, 4), (0, -4))]
    crv = add(ArcCurve(Circle(Plane.WorldXY, 7)))
    view_on([a, b], Vector3d(0, 1, -0.8))
    rec.hold(1.0, "Перенос с сетки на сетку: GP_FlowMesh")
    select(crv, *gems)
    run_with_window(rec, "_GP_FlowMesh _-SelName fm_src _-SelName fm_dst", [
        (0.3, None, "Раскладка с ровной сетки переносится на изогнутую"),
        (3.0, press("ПЕРЕНЕСТИ"), "ПЕРЕНЕСТИ"),
    ])
    rec.hold(1.2, "Готово. Теперь двигаем оригинал на ровной сетке…")
    select(gems[0])
    Rhino.RhinoApp.RunScript("_-Move 0,0,0 -3,3,0", False)
    doc.Objects.UnselectAll()
    rec.hold(2.4, "…и копия на изогнутой переехала сама (History)")



def bump_mesh(name, size=12, height=3.0, shift=Vector3d(0, 0, 0)):
    m = Mesh.CreateFromPlane(Plane.WorldXY, Interval(-size, size), Interval(-size, size), 30, 30)
    for i in range(m.Vertices.Count):
        v = m.Vertices[i]
        m.Vertices.SetVertex(i, v.X, v.Y, height * math.exp(-(v.X * v.X + v.Y * v.Y) / (size * 3.0)))
    m.Normals.ComputeNormals()
    m.Translate(shift)
    return add(m, name=name)


def d_ring_blank(rec):
    view_on(None, Vector3d(-0.4, 1, -0.8), BoundingBox(Point3d(-30, -22, -1), Point3d(30, 12, 1)))
    rec.hold(1.0, "Заготовка шинки: GP_RingBlank")
    run_with_window(rec, "_GP_RingBlank _Enter", [
        (0.3, None, "Окружность размера и под ней — прямая заготовка нужной длины"),
        (2.0, set_field("Размер", 18.0), "Размер 18"),
        (3.6, set_field("Толщина шинки, мм", 1.6), "Толщина 1.6 мм — заготовка длиннее (по средней линии)"),
        (5.6, set_field("Толщина шинки, мм", 2.2), "2.2 мм"),
        (7.2, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.0, "Готово: длину заготовки можно сразу резать из полосы")


def d_ring_size_of(rec):
    c = add(xz_circle(8.75))
    view_on([c])
    rec.hold(1.0, "Какой это размер? Выбираем кривую → GP_RingSizeOf")
    select(c)
    run_with_window(rec, "_GP_RingSizeOf", [
        (0.3, None, "Диаметр, длина и размер во всех системах"),
        (3.8, press("Закрыть"), ""),
    ])
    rec.hold(0.8)


def d_bracelet(rec):
    bangle = add(band(30.0, 32.0, 6.0), name="br_band")
    inner = add(xz_circle(30.0), name="br_inner")
    view_on([bangle])
    rec.hold(1.0, "Браслет больше/меньше: GP_BraceletResizer")
    select(bangle)
    run_with_window(rec, "_GP_BraceletResizer _-SelName br_inner", [
        (0.3, None, "Оранжевая кривая — новый внутренний размер"),
        (1.8, set_field("Ввод", 2), "Задаём в процентах"),
        (3.2, set_field("Новое значение", 112.0), "112% — на 12% больше"),
        (5.0, set_field("Ввод", 1), "…или сразу диаметр"),
        (6.4, set_field("Новое значение", 66.0), "Ø 66 мм"),
        (8.0, press("ИЗМЕНИТЬ"), "ИЗМЕНИТЬ — толщина браслета не меняется"),
    ])
    rec.hold(2.0, "Готово")


def d_gem_report(rec):
    ids = []
    for i in range(6):
        ids.append(add(gem(-7 + i * 1.65, 0, 0, 1.5), layer_name="Gems"))
    for i in range(4):
        ids.append(add(gem(-6 + i * 2.65, 4, 0, 2.5), layer_name="Gems"))
    ids.append(add(gem(0, 9, 0, 4.0), layer_name="Gems"))
    view_on(ids, Vector3d(-0.3, 0.7, -1))
    rec.hold(1.0, "Отчёт по камням: GP_GemReport (Enter — все камни со слоя Gems)")
    run_with_window(rec, "_GP_GemReport _Enter", [
        (0.3, None, "Сколько камней каждого размера и сколько карат"),
        (2.6, set_field("Камень", 1), "Это рубины — караты пересчитались"),
        (4.6, set_field("Камень", 3), "Изумруды"),
        (6.4, set_field("Камень", 0), "Бриллианты"),
        (8.0, press("Закрыть"), ""),
    ])
    rec.hold(0.8)


def d_prong_guides(rec):
    ids = [add(gem(0, 0, 0, 2), layer_name="Gems")]
    for k in range(6):
        a = math.radians(60 * k)
        ids.append(add(gem(2.15 * math.cos(a), 2.15 * math.sin(a), 0, 2), layer_name="Gems"))
    view_on(ids, Vector3d(-0.2, 0.5, -1))
    rec.hold(1.0, "Точки под крапана для паве: GP_ProngGuides")
    run_with_window(rec, "_GP_ProngGuides _Enter _Enter", [
        (0.3, set_field("Точки", 0), "Между двумя камнями"),
        (2.2, set_field("Точки", 1), "Между тремя — как в паве"),
        (4.0, set_field("Точки", 2), "Все сразу"),
        (5.6, set_field("Макс. зазор между камнями, мм", 0.05), "Меньше зазор — меньше соседей"),
        (7.2, set_field("Макс. зазор между камнями, мм", 0.8), "Обратно 0.8"),
        (8.6, press("ПОСТАВИТЬ ТОЧКИ"), "ПОСТАВИТЬ ТОЧКИ — ставь крапана привязкой Point"),
    ])
    rec.hold(2.0, "Готово")


def d_curve_unroll(rec):
    a = add(xz_circle(8.5))
    b = add(ArcCurve(Circle(Plane.WorldXY, 6)))
    view_on(None, Vector3d(-0.3, 1, -0.8), BoundingBox(Point3d(-12, -45, -9), Point3d(60, 10, 9)))
    rec.hold(1.0, "Длина кривой в прямую: GP_CurveUnroll")
    select(a, b)
    run_with_window(rec, "_GP_CurveUnroll 0,-25,0", [
        (0.3, None, "Каждая кривая — прямая той же длины, с подписью"),
        (2.4, set_field("Расстояние между линиями", 8.0), "Разнести линии"),
        (4.4, press("СОЗДАТЬ"), "СОЗДАТЬ и указать точку"),
    ])
    rec.hold(2.0, "Готово: длины для заготовок")


def d_flow_curve(rec):
    ring = add(band(8.5, 10.0, 3.0), name="fc_ring", layer_name="Metal")
    dst = add(xz_circle(10.0), name="fc_dst")
    base = add(LineCurve(Point3d(-8, -25, 0), Point3d(8, -25, 0)), name="fc_base")
    gems = [add(gem(-6 + i * 2.0, -25, 0.45, 1.6), layer_name="Gems") for i in range(7)]
    view_on(None, Vector3d(-0.5, 1, -0.5))
    rec.hold(1.2, "Узор с прямой — на кольцо: GP_FlowCurveOnObject")
    select(*gems)
    run_with_window(rec, "_GP_FlowCurveOnObject _-SelName fc_base _-SelName fc_dst _-SelName fc_ring", [
        (0.3, None, "Базовая прямая → кривая на кольце, по нормали поверхности"),
        (1.8, press("Предпросмотр"), "Предпросмотр"),
        (4.0, set_field("Оставить оригиналы (копия)", True), "Оставить оригиналы"),
        (5.4, press("ПЕРЕНЕСТИ"), "ПЕРЕНЕСТИ"),
    ])
    rec.hold(2.0, "Готово: камни встали на кольцо")


def d_rope(rec):
    c = add(ArcCurve(Circle(Plane.WorldXY, 10)))
    view_on([c], Vector3d(-0.4, 1, -0.7))
    rec.hold(1.0, "Витой жгут: GP_RopeBuilder")
    select(c)
    run_with_window(rec, "_GP_RopeBuilder", [
        (0.3, set_field("Диаметр жгута, мм", 2.0), "Пряди видно сразу"),
        (2.0, set_field("Количество прядей", 5), "5 прядей"),
        (3.6, set_field("Шаг витка, мм", 6.0), "Длинный шаг"),
        (5.0, set_field("Шаг витка, мм", 3.0), "Короткий шаг"),
        (6.4, set_field("Направление", 1), "Левая навивка"),
        (8.0, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.0, "Готово")


def d_milgrain(rec):
    c = add(ArcCurve(Circle(Plane.WorldXY, 5)))
    view_on([c], Vector3d(-0.4, 1, -0.9))
    rec.hold(1.0, "Мильгрейн по краю: GP_Milgrain")
    select(c)
    run_with_window(rec, "_GP_Milgrain", [
        (0.3, set_field("Диаметр шарика", 0.4), "Шарики 0.4 мм"),
        (2.0, set_field("Диаметр шарика", 0.7), "0.7 мм"),
        (3.6, set_field("Перекрытие (меньше 0 — зазор)", -0.15), "С зазором"),
        (5.2, set_field("Перекрытие (меньше 0 — зазор)", 0.1), "Внахлёст"),
        (6.8, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.0, "Готово")


def d_text_object(rec):
    plate = add(Box(BoundingBox(Point3d(-14, -6, 0), Point3d(14, 6, 2))).ToBrep())
    view_on([plate], Vector3d(-0.2, 0.7, -1))
    rec.hold(1.0, "Объёмный текст: выбираем деталь и точку → GP_TextObject")
    select(plate)
    run_with_window(rec, "_GP_TextObject 0,0,2", [
        (0.3, set_field("Текст", "GOLD"), "Пишем текст"),
        (2.0, set_field("Высота букв, мм", 4.0), "Высота 4 мм"),
        (3.6, set_field("Поворот, °", 20.0), "Поворот"),
        (5.0, set_field("Поворот, °", 0.0), ""),
        (5.6, set_field("Тип", 1), "Рельеф наружу"),
        (7.2, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.0, "Готово")


def d_flip_rotate(rec):
    ring = add(band(8.5, 10.0, 2.6))
    g = add(gem(0, 0, 10.9, 3.0), layer_name="Gems")
    view_on(None, Vector3d(-0.6, 1, -0.55), BoundingBox(Point3d(-14, -14, -14), Point3d(14, 14, 14)))
    rec.hold(1.0, "Повернуть модель для чертежа: GP_FlipRotate")
    select(ring, g)
    run_with_window(rec, "_GP_FlipRotate", [
        (0.3, None, "Каждая кнопка поворачивает сразу"),
        (1.6, press("↻  Вокруг X"), "Вокруг X на 90°"),
        (3.2, press("↻  Вокруг Z"), "Вокруг Z"),
        (4.8, press("⇅  Перевернуть"), "Перевернуть"),
        (6.4, press("⤓  Поставить на CPlane"), "Поставить на CPlane"),
        (8.0, press("ГОТОВО"), "ГОТОВО"),
    ])
    rec.hold(1.6, "Готово")


def d_shell(rec):
    ring = add(band(8.5, 12.0, 6.0))
    view_on([ring])
    rec.hold(1.0, "Облегчить массивную деталь: GP_ShellObject")
    select(ring)
    run_with_window(rec, "_GP_ShellObject", [
        (0.3, set_field("Толщина стенки, мм", 0.8), "Стенка 0.8 мм"),
        (1.6, press("Предпросмотр"), "Предпросмотр — красный каттер внутри и сколько металла уйдёт"),
        (6.0, press("СОЗДАТЬ"), "СОЗДАТЬ — каттер на слое GP_Cutters"),
    ])
    rec.hold(2.0, "Дальше BooleanDifference — деталь станет полой и легче")


def d_cover(rec):
    ring = add(band(8.5, 10.0, 2.6))
    g = add(gem(0, 0, 10.9, 3.0), layer_name="Gems")
    view_on([ring, g])
    rec.hold(1.0, "Обтянуть сеткой: GP_CoverObject")
    select(ring, g)
    run_with_window(rec, "_GP_CoverObject", [
        (0.3, set_field("Размер треугольника, мм (меньше — точнее)", 0.2), "Точность сетки"),
        (0.8, set_field("Закрыть дырки в объектах", False), ""),
        (1.6, press("Предпросмотр"), "Предпросмотр — одна замкнутая сетка"),
        (5.0, set_field("Срезать низ на, мм (0 — не срезать)", 1.0), "Срезать низ — ровное основание"),
        (6.0, press("Предпросмотр"), "Предпросмотр"),
        (9.0, press("СОЗДАТЬ"), "СОЗДАТЬ"),
    ])
    rec.hold(2.0, "Готово")


def d_select_similar(rec):
    ids = [add(sphere(x * 3.0, 0, 0, 1.0)) for x in range(4)]
    ids += [add(sphere(x * 3.0, 4, 0, 1.05)) for x in range(2)]
    ids += [add(sphere(x * 4.0, 9, 0, 1.6)) for x in range(3)]
    view_on(ids, Vector3d(-0.3, 0.8, -0.9))
    rec.hold(1.0, "Выбрать похожие: образец → GP_SelectSimilar")
    select(ids[0])
    run_with_window(rec, "_GP_SelectSimilar", [
        (0.3, set_field("Допуск, %", 0.0), "Точно такие же — 4"),
        (2.2, set_field("Допуск, %", 20.0), "Допуск 20% — добавились чуть больше"),
        (4.2, set_field("Допуск, %", 5.0), "5%"),
        (5.8, press("ВЫБРАТЬ"), "ВЫБРАТЬ"),
    ])
    rec.hold(1.6, "Выделены")


def d_export_obj(rec):
    ring = add(band(8.5, 10.0, 2.6))
    view_on([ring])
    rec.hold(1.0, "Экспорт в OBJ для ZBrush / KeyShot: GP_ExportObj")
    select(ring)
    run_with_window(rec, "_GP_ExportObj", [
        (0.3, set_field("Качество", 2), "Гладкая сетка"),
        (1.8, set_field("Ось Y вверх (ZBrush, Blender, KeyShot)", True), "Ось Y вверх — как ждут ZBrush и Blender"),
        (3.6, set_field("Группы", 1), "Группы по слоям"),
        (5.2, press("Отмена"), "Дальше «СОХРАНИТЬ» — откроется обычное окно сохранения файла"),
    ])
    rec.hold(1.6)


def d_export_stl(rec):
    ring = add(band(8.5, 10.0, 2.6))
    g = add(gem(0, 0, 10.9, 3.0))
    view_on([ring, g])
    rec.hold(1.0, "Каждая деталь — в свой STL: GP_ExportEachSTL")
    select(ring, g)
    run_with_window(rec, "_GP_ExportEachSTL", [
        (0.3, None, "Для литейки и печати, сразу в миллиметрах"),
        (2.0, set_field("Качество", 2), "Гладкая сетка"),
        (3.8, press("Отмена"), "Дальше «ВЫБРАТЬ ПАПКУ» — и все файлы записаны"),
    ])
    rec.hold(1.6)


def d_drop(rec):
    bump_mesh("dr_tgt", 12, 4.0)
    ids = [add(gem(x, y, 12, 2.4), layer_name="Gems") for x, y in ((-6, -4), (0, 0), (5, 3), (-3, 6))]
    view_on(None, Vector3d(-0.5, 1, -0.45))
    rec.hold(1.0, "Уронить на поверхность: GP_DropToSurface")
    select(*ids)
    run_with_window(rec, "_GP_DropToSurface _-SelName dr_tgt _Enter", [
        (0.3, None, "Видно, куда упадёт каждый"),
        (2.0, set_field("Наклонить по поверхности", True), "Наклонить по поверхности"),
        (3.8, set_field("Объекты", 1), "Все вместе — одним куском"),
        (5.4, set_field("Объекты", 0), "Каждый отдельно"),
        (6.8, press("УРОНИТЬ"), "УРОНИТЬ"),
    ])
    rec.hold(2.0, "Готово")


def cubes():
    return [add(Box(BoundingBox(Point3d(x * 4 - 1, -1, 0), Point3d(x * 4 + 1, 1, 2))).ToBrep()) for x in range(6)]


def d_rotate_each(rec):
    ids = cubes()
    view_on(ids, Vector3d(-0.3, 1, -0.8))
    rec.hold(1.0, "Повернуть каждый вокруг своего центра: GP_RotateEach")
    select(*ids)
    run_with_window(rec, "_GP_RotateEach", [
        (0.3, set_field("Угол, °", 45.0), "Все на 45°"),
        (2.0, set_field("Случайно, до этого угла в обе стороны", True), "Случайно"),
        (3.6, press("🎲  Перемешать"), "Перемешать"),
        (5.0, set_field("Ось", 0), "Вокруг X"),
        (6.6, press("ПОВЕРНУТЬ"), "ПОВЕРНУТЬ"),
    ])
    rec.hold(1.8, "Готово")


def d_scale_each(rec):
    ids = cubes()
    view_on(ids, Vector3d(-0.3, 1, -0.8))
    rec.hold(1.0, "Масштаб каждого: GP_ScaleEach")
    select(*ids)
    run_with_window(rec, "_GP_ScaleEach", [
        (0.3, set_field("Коэффициент (или «от»)", 1.5), "Каждый ×1.5 от своего центра"),
        (2.0, set_field("Точка опоры", 1), "От низа — стоят на месте"),
        (3.6, set_field("Случайно в диапазоне", True), "Случайно от…"),
        (4.4, set_field("Коэффициент (или «от»)", 0.6), "0.6"),
        (5.0, set_field("До (для случайного)", 1.6), "…до 1.6"),
        (6.6, press("МАСШТАБ"), "МАСШТАБ"),
    ])
    rec.hold(1.8, "Готово")


def d_simulation(rec):
    tray = add(box(-15, -15, 0, 15, 15, 1), name="sim_tray")
    balls = [add(sphere(x, y, z, 1.0)) for x, y, z in ((0, 0, 14), (1.2, 0.5, 18), (-1, 1, 22), (0.5, -1.2, 26), (-0.6, -0.4, 30))]
    setf("GP_ChainBuilder", "s_length", 4.0)
    setf("GP_ChainBuilder", "s_width", 2.6)
    setf("GP_ChainBuilder", "s_wire", 0.6)
    setf("GP_ChainBuilder", "s_twist", 90.0)
    path = add(LineCurve(Point3d(-12, 25, 22), Point3d(12, 25, 22)))
    select(path)
    Rhino.RhinoApp.RunScript("_-GP_ChainBuilder", False)
    doc.Objects.Delete(path, True)
    links = [o for o in doc.Objects if isinstance(o, Rhino.DocObjects.InstanceObject)]
    links.sort(key=lambda o: o.Geometry.GetBoundingBox(True).Center.X)
    a = links[0].Attributes.Duplicate()
    a.Name = "sim_anchor"
    doc.Objects.ModifyAttributes(links[0], a, True)
    view_on(None, Vector3d(-0.6, 1, -0.35), BoundingBox(Point3d(-16, -16, 0), Point3d(16, 28, 30)))
    rec.hold(1.4, "Физика: шарики падают на поднос, цепочка висит на первом звене — GP_Simulation")
    setf("GP_Simulation", "s_floor", True)
    setf("GP_Simulation", "s_steps", 700)
    select(*(balls + [o.Id for o in links]))
    rec.caption = "Цепочка провисает и складывается как настоящая"
    run_with_window(rec, "_-GP_Simulation _-SelName sim_tray _Enter _-SelName sim_anchor _Enter", [])
    rec.hold(2.2, "Готово: так раскладывают цепочки и колье для рендера")


def d_help(rec):
    view_on(None)
    rec.hold(0.8, "Все команды с описанием: GP_Help")
    run_with_window(rec, "_GP_Help", [
        (0.3, None, "Список всех команд GoldPlus"),
        (4.0, press("Закрыть"), ""),
    ])
    rec.hold(0.6)


def sphere(x, y, z, r):
    return Brep.CreateFromSphere(Sphere(Point3d(x, y, z), r))


def box(x0, y0, z0, x1, y1, z1):
    return Box(BoundingBox(Point3d(x0, y0, z0), Point3d(x1, y1, z1))).ToBrep()

def main():
    doc.AdjustModelUnitSystem(Rhino.UnitSystem.Millimeters, False)
    doc.ModelAbsoluteTolerance = 0.001
    try:
        gp_type("GoldWindow")
    except Exception:
        Rhino.PlugIns.PlugIn.LoadPlugIn(os.path.normpath(os.path.join(HERE, "..", "bin", "GoldPlus.rhp")))
    only = os.environ.get("GP_DEMOS")
    demos = [
        ("01_gems_on_curve", "GP_GemsOnCurve — камни по кривой", d_gems_on_curve),
        ("02_prong_builder", "GP_ProngBuilder + GP_Edit — крапаны", d_prong_builder),
        ("03_ring_size", "GP_RingSize — размер кольца", d_ring_size),
        ("04_cathedral", "GP_SideCathedralRing — шинка кафедрал", d_cathedral),
        ("05_chain", "GP_ChainBuilder — цепочка", d_chain),
        ("06_engrave", "GP_RingEngrave — гравировка", d_engrave),
        ("07_gem_collision", "GP_GemCollision — проверка камней", d_gem_collision),
        ("08_thin_spots", "GP_ThinSpots — тонкие места", d_thin_spots),
        ("09_metal_weight", "GP_MetalWeight — вес металла", d_metal_weight),
        ("10_scatter", "GP_Scatter — раскидать", d_scatter),
        ("11_flow_mesh", "GP_FlowMesh — перенос по сетке", d_flow_mesh),
        ("12_ring_blank", "GP_RingBlank — заготовка шинки", d_ring_blank),
        ("13_ring_size_of", "GP_RingSizeOf — размер по кривой", d_ring_size_of),
        ("14_bracelet", "GP_BraceletResizer — размер браслета", d_bracelet),
        ("15_gem_report", "GP_GemReport — отчёт по камням", d_gem_report),
        ("16_prong_guides", "GP_ProngGuides — точки под крапана", d_prong_guides),
        ("17_curve_unroll", "GP_CurveUnroll — кривая в прямую", d_curve_unroll),
        ("18_flow_curve", "GP_FlowCurveOnObject — узор на кольцо", d_flow_curve),
        ("19_rope", "GP_RopeBuilder — жгут", d_rope),
        ("20_milgrain", "GP_Milgrain — мильгрейн", d_milgrain),
        ("21_text_object", "GP_TextObject — объёмный текст", d_text_object),
        ("22_flip_rotate", "GP_FlipRotate — поворот модели", d_flip_rotate),
        ("23_shell", "GP_ShellObject — облегчение", d_shell),
        ("24_cover", "GP_CoverObject — обтянуть сеткой", d_cover),
        ("25_select_similar", "GP_SelectSimilar — выбрать похожие", d_select_similar),
        ("26_export_obj", "GP_ExportObj — экспорт OBJ", d_export_obj),
        ("27_export_stl", "GP_ExportEachSTL — STL по деталям", d_export_stl),
        ("28_drop", "GP_DropToSurface — уронить", d_drop),
        ("29_rotate_each", "GP_RotateEach — повернуть каждый", d_rotate_each),
        ("30_scale_each", "GP_ScaleEach — масштаб каждого", d_scale_each),
        ("31_simulation", "GP_Simulation — физика", d_simulation),
        ("32_help", "GP_Help — все команды", d_help),
        ("33_ring_profile", "GP_RingProfile — шинка по профилю", d_ring_profile),
        ("34_thickness_at", "GP_ThicknessAt — толщина в точке", d_thickness_at),
        ("35_closest_distance", "GP_ClosestDistance — минимальное расстояние", d_closest_distance),
        ("36_smart_curve", "GP_SmartCurve — умная кривая", d_smart_curve),
        ("37_smart_curve_on_object", "GP_SmartCurveOnObject — кривая по объекту", d_smart_curve_on_object),
        ("38_select_same_gems", "GP_SelectSameGems — камни того же размера", d_select_same_gems),
        ("39_support", "GP_Support — опоры", d_support),
        ("40_sprue", "GP_Sprue — литники", d_sprue),
        ("41_gem_cutter", "GP_GemCutter — каттеры под камни", d_gem_cutter),
        ("42_bezel", "GP_Bezel — обхват под камень", d_bezel),
        ("43_prongs_in_line", "GP_ProngsInLine — крапаны в линию", d_prongs_in_line),
    ]
    queue = [d for d in demos if not only or d[0] in only.split(",")]
    return queue


def finish():
    log.append({"done": True})
    with open(LOG, "w", encoding="utf-8") as f:
        json.dump(log, f, ensure_ascii=False, indent=2)
    for d in Rhino.RhinoDoc.OpenDocuments():
        d.Modified = False
    Rhino.RhinoApp.RunScript("_-Exit", False)


# Every demo runs from an Idle event, outside the script command, so its commands start like a user's click
state = {"queue": [], "busy": False}


def on_idle(sender, e):
    if state["busy"]:
        return
    state["busy"] = True
    Rhino.RhinoApp.Idle -= handler
    try:
        if state["queue"]:
            name, title, fn = state["queue"].pop(0)
            demo(name, title, fn)
    except Exception:
        log.append({"idle_error": traceback.format_exc()})
    if state["queue"]:
        state["busy"] = False
        Rhino.RhinoApp.Idle += handler
    else:
        finish()


handler = System.EventHandler(on_idle)
try:
    state["queue"] = main()
    Rhino.RhinoApp.Idle += handler
except Exception:
    log.append({"fatal": traceback.format_exc()})
    finish()
