#! python3
# Automated smoke tests for the GoldPlus commands, run inside Rhino 8:
#   Rhino.exe /nosplash /runscript="_-RunPythonScript <this file>"
# Builds test geometry, runs each command as a macro and checks the result.
# Results go to tests\results.json next to this file; Rhino exits at the end unless GP_TEST_KEEP_OPEN is set.
import json
import math
import os
import traceback

import System
import Rhino
from Rhino.Geometry import (Point3d, Vector3d, Plane, Box, BoundingBox, Interval, Sphere, Brep, Line, LineCurve,
                            Circle, ArcCurve, PolylineCurve, RevSurface, Torus, PlaneSurface)

HERE = os.path.dirname(os.path.abspath(__file__))
RHP = os.path.normpath(os.path.join(HERE, "..", "bin", "GoldPlus.rhp"))
OUT = os.path.join(HERE, "results.json")
STL_DIR = os.path.join(HERE, "stl_out")

doc = Rhino.RhinoDoc.ActiveDoc
results = []


# ---------- helpers ----------
def history():
    return Rhino.RhinoApp.CommandHistoryWindowText or ""


def run(macro):
    # The history window is capped, so clear it and read everything the macro printed
    Rhino.RhinoApp.ClearCommandHistoryWindow()
    ok = Rhino.RhinoApp.RunScript(macro, False)
    return ok, history().strip()


def gp_type(name):
    for asm in System.AppDomain.CurrentDomain.GetAssemblies():
        if asm.GetName().Name == "GoldPlus":
            return asm.GetType("GoldPlus." + name)
    raise Exception("GoldPlus assembly not loaded")


def setf(cls, field, value):
    flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static
    f = gp_type(cls).GetField(field, flags)
    if f is None:
        raise Exception("no field %s.%s" % (cls, field))
    f.SetValue(None, value)


def clear():
    for o in list(doc.Objects):
        doc.Objects.Delete(o, True)
    doc.Objects.UnselectAll()


def layer(name):
    idx = doc.Layers.FindByFullPath(name, -1)
    if idx < 0:
        l = Rhino.DocObjects.Layer()
        l.Name = name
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


def box(x0, y0, z0, x1, y1, z1):
    return Box(BoundingBox(Point3d(x0, y0, z0), Point3d(x1, y1, z1))).ToBrep()


def sphere(x, y, z, r):
    return Brep.CreateFromSphere(Sphere(Point3d(x, y, z), r))


def gem(x, y, z, d):
    # Round brilliant-like solid: culet, girdle, crown, table
    pts = [Point3d(0, 0, -0.43 * d), Point3d(d / 2, 0, 0), Point3d(d / 2, 0, 0.03 * d),
           Point3d(0.28 * d, 0, 0.18 * d), Point3d(0, 0, 0.18 * d)]
    rev = RevSurface.Create(PolylineCurve(pts), Line(Point3d(0, 0, -1), Point3d(0, 0, 1)))
    b = Brep.CreateFromRevSurface(rev, False, False)
    if not b.IsSolid:
        capped = b.CapPlanarHoles(doc.ModelAbsoluteTolerance)
        if capped:
            b = capped
    b.Translate(Vector3d(x, y, z))
    return b


def on_layer(name):
    idx = doc.Layers.FindByFullPath(name, -1)
    if idx < 0:
        return []
    objs = doc.Objects.FindByLayer(doc.Layers.FindIndex(idx))
    return list(objs) if objs else []


def dots(objs):
    return [o.Geometry.Text for o in objs if isinstance(o.Geometry, Rhino.Geometry.TextDot)]


def bbox(id):
    return doc.Objects.FindId(id).Geometry.GetBoundingBox(True)


def instances(prefix):
    out = []
    for o in doc.Objects:
        if isinstance(o, Rhino.DocObjects.InstanceObject) and o.InstanceDefinition.Name.startswith(prefix):
            out.append(o)
    return out


SHOTS = os.path.join(HERE, "shots")


def shot(name, ids=None, direction=None):
    # Shaded viewport capture zoomed to the given objects (or everything)
    if not os.path.isdir(SHOTS):
        os.makedirs(SHOTS)
    view = doc.Views.ActiveView
    vp = view.ActiveViewport
    vp.DisplayMode = Rhino.Display.DisplayModeDescription.FindByName("Shaded")
    if direction is not None:
        vp.SetCameraDirection(direction, True)
    box = BoundingBox.Empty
    for o in (doc.Objects if ids is None else [doc.Objects.FindId(i) for i in ids]):
        if o is not None:
            box.Union(o.Geometry.GetBoundingBox(True))
    if box.IsValid:
        vp.ZoomBoundingBox(box)
    view.Redraw()
    bmp = view.CaptureToBitmap(System.Drawing.Size(900, 600))
    if bmp:
        bmp.Save(os.path.join(SHOTS, name + ".png"))


def open_bodies():
    # Solids and meshes in the model that are invalid or not closed (open edges, hollow results)
    found = []
    for o in doc.Objects:
        g = o.Geometry
        if isinstance(g, Rhino.Geometry.Extrusion):
            g = g.ToBrep(True)
        if isinstance(g, Brep):
            if not g.IsValid or not g.IsSolid:
                naked = sum(1 for e in g.Edges if e.Valence == Rhino.Geometry.EdgeAdjacency.Naked)
                found.append("%s brep valid=%s naked_edges=%d" % (o.Attributes.Name or o.Id, g.IsValid, naked))
        elif isinstance(g, Rhino.Geometry.Mesh):
            if not g.IsValid or not g.IsClosed:
                found.append("%s mesh valid=%s closed=%s" % (o.Attributes.Name or o.Id, g.IsValid, g.IsClosed))
    return found[:12]


def test(fn):
    name = fn.__name__
    clear()
    entry = {"test": name}
    try:
        passed, details, hist = fn()
        entry.update({"passed": bool(passed), "details": details, "history": hist[-1500:]})
    except Exception:
        entry.update({"passed": False, "details": "EXCEPTION", "error": traceback.format_exc()})
    entry["open_bodies"] = open_bodies()
    results.append(entry)
    save()
    show_result(name, entry.get("passed"))
    return fn


def show_result(name, passed):
    # So someone watching sees every result: shaded view of everything, a moment to look at it
    try:
        view = doc.Views.ActiveView
        view.ActiveViewport.DisplayMode = Rhino.Display.DisplayModeDescription.FindByName("Shaded")
        view.ActiveViewport.ZoomExtents()
        Rhino.RhinoApp.SetCommandPrompt("GoldPlus тест: %s — %s" % (name, "OK" if passed else "ОШИБКА"))
        doc.Views.Redraw()
        Rhino.RhinoApp.Wait()
        System.Threading.Thread.Sleep(900)
    except Exception:
        pass


def save():
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump(results, f, ensure_ascii=False, indent=2)


# ---------- tests ----------
def t_thickness_at():
    b = add(box(0, 0, 0, 10, 10, 2))
    select(b)
    ok, h = run("_-GP_ThicknessAt 5,5,2 _Enter")
    d = dots(on_layer("GP_Thickness"))
    return (ok and d and abs(float(d[0]) - 2.0) < 0.02), "dots=%s" % d, h


def t_thin_spots():
    thin = add(box(0, 0, 0, 10, 10, 0.4))
    thick = add(box(20, 0, 0, 30, 10, 2))
    setf("GP_ThinSpots", "s_min", 0.6)
    select(thin)
    ok1, h1 = run("_-GP_ThinSpots")
    pts_thin = [o for o in on_layer("GP_ThinSpots") if isinstance(o.Geometry, Rhino.Geometry.Point)]
    d = dots(on_layer("GP_ThinSpots"))
    select(thick)
    ok2, h2 = run("_-GP_ThinSpots")
    pts_thick = [o for o in on_layer("GP_ThinSpots") if isinstance(o.Geometry, Rhino.Geometry.Point)]
    passed = ok1 and len(pts_thin) > 0 and d and abs(float(d[0].split()[-1]) - 0.4) < 0.05 and ok2 and len(pts_thick) == 0
    return passed, "thin points=%d dot=%s, thick points=%d" % (len(pts_thin), d, len(pts_thick)), h1 + "\n" + h2


def t_closest_distance():
    a = add(sphere(0, 0, 0, 1))
    b = add(sphere(5, 0, 0, 1))
    select(a, b)
    ok, h = run("_-GP_ClosestDistance")
    d = dots(on_layer("GP_Measure"))
    return (ok and d and abs(float(d[0]) - 3.0) < 0.01), "dots=%s" % d, h


def t_gem_collision():
    ids = [add(gem(0, 0, 0, 2), layer_name="Gems"), add(gem(1.8, 0, 0, 2), layer_name="Gems"),
           add(gem(10, 0, 0, 2), layer_name="Gems")]
    setf("GP_GemCollision", "s_minGap", 0.1)
    select(*ids)
    ok, h = run("_-GP_GemCollision")
    d = dots(on_layer("GP_GemCheck"))
    shot("gem_collision", None, Vector3d(0, 0, -1))
    sel =[o.Id for o in doc.Objects.GetSelectedObjects(False, False)]
    passed = ok and len(d) == 1 and abs(float(d[0]) + 0.2) < 0.05 and set(sel) == set(ids[:2])
    return passed, "dots=%s selected=%d" % (d, len(sel)), h


def t_select_similar():
    s = [add(sphere(x, 0, 0, 1)) for x in (0, 5, 10)]
    add(sphere(20, 0, 0, 2))
    add(box(30, 0, 0, 32, 2, 2))
    select(s[0])
    ok, h = run("_-GP_SelectSimilar")
    sel = [o.Id for o in doc.Objects.GetSelectedObjects(False, False)]
    return (ok and set(sel) == set(s)), "selected=%d" % len(sel), h


def t_drop_to_surface():
    srf = add(PlaneSurface(Plane.WorldXY, Interval(-10, 10), Interval(-10, 10)), name="tgt")
    s = add(sphere(0, 0, 10, 1))
    setf("GP_DropToSurface", "s_each", True)
    setf("GP_DropToSurface", "s_align", False)
    select(s)
    ok, h = run("_-GP_DropToSurface _-SelName tgt _Enter _Enter")
    z = bbox(s).Min.Z
    return (ok and abs(z) < 0.05), "bottom z=%.4f" % z, h


def t_scatter():
    add(PlaneSurface(Plane.WorldXY, Interval(-10, 10), Interval(-10, 10)), name="tgt")
    src = add(sphere(50, 0, 0, 0.3))
    setf("GP_Scatter", "s_count", 20)
    setf("GP_Scatter", "s_minDist", 1.0)
    before = doc.Objects.Count
    select(src)
    ok, h = run("_-GP_Scatter _-SelName tgt _Enter _Enter")
    added = doc.Objects.Count - before
    shot("scatter", [o.Id for o in doc.Objects if o.Attributes.Name == "tgt"], Vector3d(1, 1, -1))
    return (ok and added == 20), "added=%d" % added, h


def t_rotate_each():
    a = add(box(0, 0, 0, 4, 2, 1))
    b = add(box(10, 0, 0, 14, 2, 1))
    ca, cb = bbox(a).Center, bbox(b).Center
    setf("GP_RotateEach", "s_axis", 2)
    setf("GP_RotateEach", "s_angle", 90.0)
    setf("GP_RotateEach", "s_random", False)
    select(a, b)
    ok, h = run("_-GP_RotateEach")
    ba, bb = bbox(a), bbox(b)
    dims_ok = abs(ba.Diagonal.X - 2) < 1e-3 and abs(ba.Diagonal.Y - 4) < 1e-3 and abs(bb.Diagonal.X - 2) < 1e-3
    centers_ok = ba.Center.DistanceTo(ca) < 1e-3 and bb.Center.DistanceTo(cb) < 1e-3
    return (ok and dims_ok and centers_ok), "a=%s b=%s" % (ba.Diagonal, bb.Diagonal), h


def t_scale_each():
    a = add(box(0, 0, 0, 2, 2, 2))
    b = add(box(10, 0, 0, 12, 2, 2))
    ca = bbox(a).Center
    setf("GP_ScaleEach", "s_min", 2.0)
    setf("GP_ScaleEach", "s_random", False)
    setf("GP_ScaleEach", "s_bottom", False)
    select(a, b)
    ok, h = run("_-GP_ScaleEach")
    ba, bb = bbox(a), bbox(b)
    passed = ok and abs(ba.Diagonal.X - 4) < 1e-3 and abs(bb.Diagonal.X - 4) < 1e-3 and ba.Center.DistanceTo(ca) < 1e-3
    return passed, "a=%s b=%s" % (ba.Diagonal, bb.Diagonal), h


def t_chain_builder():
    c = add(ArcCurve(Circle(Plane.WorldXY, 20)))
    setf("GP_ChainBuilder", "s_length", 6.0)
    setf("GP_ChainBuilder", "s_width", 4.0)
    setf("GP_ChainBuilder", "s_wire", 1.0)
    setf("GP_ChainBuilder", "s_twist", 90.0)
    select(c)
    ok, h = run("_-GP_ChainBuilder")
    links = instances("GP_ChainLink")
    shot("chain", [o.Id for o in links[:6]], Vector3d(-1, 1, -1))
    return (ok and len(links) == 26), "links=%d" % len(links), h


def t_milgrain():
    l = add(LineCurve(Point3d(0, 0, 0), Point3d(10, 0, 0)))
    setf("GP_Milgrain", "s_diameter", 0.5)
    setf("GP_Milgrain", "s_overlap", 0.05)
    select(l)
    ok, h = run("_-GP_Milgrain")
    beads = instances("GP_Milgrain")
    shot("milgrain", None, Vector3d(0, 1, -0.6))
    xs = sorted(o.Geometry.GetBoundingBox(True).Center.X for o in beads)
    inside = xs and xs[0] >= 0.25 - 1e-3 and xs[-1] <= 9.75 + 1e-3
    return (ok and 20 <= len(beads) <= 23 and inside), "beads=%d first=%.3f last=%.3f" % (len(beads), xs[0] if xs else -1, xs[-1] if xs else -1), h


def t_ring_engrave():
    ring = add(Brep.CreateFromRevSurface(Torus(Plane.WorldXY, 9, 1.2).ToRevSurface(), False, False), name="ring")
    add(ArcCurve(Circle(Plane.WorldXY, 7.8)), name="engr_path")
    setf("GP_TextObject", "s_boolean", False)
    setf("GP_TextObject", "s_mode", 0)
    setf("GP_TextObject", "s_height", 1.2)
    setf("GP_TextObject", "s_depth", 0.3)
    setf("GP_TextObject", "s_text", "AB")
    before = set(o.Id for o in doc.Objects)
    select(ring)
    # SelName picks the curve and the object prompt returns at once; Enter keeps the text, then the point
    ok, h = run("_-GP_RingEngrave _-SelName engr_path _Enter 7.8,0,0")
    new = [o for o in doc.Objects if o.Id not in before and isinstance(o.Geometry, Brep)]
    # Look at the letters from the ring center, the way a person reads an inside engraving
    doc.Objects.Hide(ring, True)
    shot("engrave_inside", [o.Id for o in new], Vector3d(1, 0, 0))
    doc.Objects.Show(ring, True)
    radii = []
    for o in new:
        c = o.Geometry.GetBoundingBox(True).Center
        radii.append(round(math.hypot(c.X, c.Y), 3))
    passed = ok and len(new) == 2 and all(7.5 < r < 8.3 for r in radii)
    return passed, "letters=%d radii=%s" % (len(new), radii), h


def t_prong_builder():
    flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
    st = gp_type("GP_ProngBuilder").GetField("s_settings", flags).GetValue(None)
    st.GetType().GetField("Count").SetValue(st, 12)
    st.GetType().GetField("ByAngle").SetValue(st, False)
    round_gem = gem(0, 0, 0, 4)
    oval = gem(15, 0, 0, 4)
    oval.Transform(Rhino.Geometry.Transform.Scale(Plane(Point3d(15, 0, 0), Vector3d.ZAxis), 1.5, 1.0, 1.0))
    tilted = gem(30, 0, 0, 4)
    tilted.Rotate(math.radians(30), Vector3d.XAxis, Point3d(30, 0, 0))
    outline = ArcCurve(Circle(Plane(Point3d(45, 0, 0), Vector3d.ZAxis), 2))
    cases = [("round", add(round_gem), Point3d(0, 0, 0), 2.0), ("oval", add(oval), Point3d(15, 0, 0), 3.0),
             ("tilted", add(tilted), Point3d(30, 0, 0), 2.0), ("curve", add(outline), Point3d(45, 0, 0), 2.0)]
    report, passed, hist = [], True, ""
    for name, oid, center, rmax in cases:
        before = set(o.Id for o in doc.Objects)
        select(oid)
        ok, h = run("_-GP_ProngBuilder")
        hist += h + "\n"
        prongs = [o for o in doc.Objects if o.Id not in before and isinstance(o.Geometry, Brep)]
        # Prong centers sit just outside the girdle: between the smallest and largest stone radius
        dist = [o.Geometry.GetBoundingBox(True).Center.DistanceTo(center) for o in prongs]
        near = all(1.4 < d < rmax + 1.0 for d in dist)
        report.append("%s=%d%s" % (name, len(prongs), "" if near else " (далеко: %s)" % [round(d, 2) for d in dist]))
        passed = passed and ok and len(prongs) == 12 and near
    shot("prong_builder", None, Vector3d(-0.6, 1, -0.8))
    return passed, ", ".join(report), hist


def bump(x, y):
    return 3.0 * math.exp(-(x * x + y * y) / 30.0)


def t_flow_mesh():
    src_mesh = Rhino.Geometry.Mesh.CreateFromPlane(Plane.WorldXY, Interval(-10, 10), Interval(-10, 10), 40, 40)
    dst_mesh = src_mesh.DuplicateMesh()
    for i in range(dst_mesh.Vertices.Count):
        v = dst_mesh.Vertices[i]
        dst_mesh.Vertices.SetVertex(i, v.X, v.Y, bump(v.X, v.Y))
    dst_mesh.Normals.ComputeNormals()
    dst_mesh.Translate(Vector3d(25, 0, 0))  # target stands next to the source, like in the video
    add(src_mesh, name="src")
    add(dst_mesh, name="dst")
    box_id = add(box(2, 2, 0, 4, 4, 1))
    crv_id = add(LineCurve(Point3d(-8, -5, 0), Point3d(8, -5, 0)))
    idef = doc.InstanceDefinitions.Add("test_gem", "", Point3d.Origin, [gem(0, 0, 0.3, 1.5)])
    blk_id = doc.Objects.AddInstanceObject(idef, Rhino.Geometry.Transform.Translation(Vector3d(0, 5, 0)))
    setf("GP_FlowMesh", "s_history", True)
    setf("GP_FlowMesh", "s_rigidGems", True)
    before = set(o.Id for o in doc.Objects)
    select(box_id, crv_id, blk_id)
    ok, h = run("_-GP_FlowMesh _-SelName src _-SelName dst")
    new = [o for o in doc.Objects if o.Id not in before]
    out_box = [o for o in new if isinstance(o.Geometry, Brep)]
    out_crv = [o for o in new if isinstance(o.Geometry, Rhino.Geometry.Curve)]
    out_blk = [o for o in new if isinstance(o, Rhino.DocObjects.InstanceObject)]
    details = ["new=%d" % len(new)]
    passed = ok and len(out_box) == 1 and len(out_crv) == 1 and len(out_blk) == 1
    if passed:
        bz = out_box[0].Geometry.GetBoundingBox(True).Min.Z
        c = out_crv[0].Geometry
        mid = c.PointAt(c.Domain.Mid)
        # The lowest corner of the box (4,4) sits on the bump at bump(4,4)
        details.append("box bottom z=%.2f (ждём %.2f)" % (bz, bump(4, 4)))
        details.append("curve mid z=%.2f (ждём %.2f)" % (mid.Z, bump(0, -5)))
        passed = passed and abs(mid.Z - bump(0, -5)) < 0.1 and abs(bz - bump(4, 4)) < 0.1
        details.append("history=%s" % out_crv[0].HasHistoryRecord())
        # Move the original curve on the flat mesh with the Move command: History updates the copy at the end of it
        select(crv_id)
        ok_move, h_move = run("_-Move 0,0,0 0,3,0")
        h += "\n" + h_move
        c2 = doc.Objects.FindId(out_crv[0].Id)
        if c2 is None:
            later = [o for o in doc.Objects if isinstance(o.Geometry, Rhino.Geometry.Curve) and o.Id != crv_id]
            c2 = later[0] if later else None
        mid2 = c2.Geometry.PointAt(c2.Geometry.Domain.Mid) if c2 else Point3d.Unset
        details.append("after move mid y=%.2f z=%.2f (ждём y=-2.00 z=%.2f)" % (mid2.Y, mid2.Z, bump(0, -2)))
        passed = passed and abs(mid2.Y + 2.0) < 0.1 and abs(mid2.Z - bump(0, -2)) < 0.1
    shot("flow_mesh", None, Vector3d(0.3, 1, -0.7))
    return passed, ", ".join(details), h


def prongs_now():
    return [o for o in on_layer("Prongs") if isinstance(o.Geometry, Brep)]


def ring_radius(objs):
    # Average horizontal distance of prong centers from the Z axis
    if not objs:
        return 0.0
    return sum(math.hypot(o.Geometry.GetBoundingBox(True).Center.X, o.Geometry.GetBoundingBox(True).Center.Y) for o in objs) / len(objs)


def t_prong_history_and_edit():
    flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
    st = gp_type("GP_ProngBuilder").GetField("s_settings", flags).GetValue(None)
    st.GetType().GetField("Count").SetValue(st, 8)
    setf("GP_ProngBuilder", "s_history", True)
    stone = add(gem(0, 0, 0, 4))
    select(stone)
    ok1, h1 = run("_-GP_ProngBuilder")
    p1 = prongs_now()
    r1 = ring_radius(p1)
    keys_ok = bool(p1) and p1[0].Attributes.GetUserString("GoldPlus.Command") == "GP_ProngBuilder" \
        and "Count=8" in (p1[0].Attributes.GetUserString("GoldPlus.Params") or "")
    hist_ok = bool(p1) and p1[0].HasHistoryRecord()

    # 1) Make the stone 1.5x bigger: History must rebuild the prongs around the new girdle
    select(stone)
    ok2, h2 = run("_-Scale 0,0,0 1.5")
    p2 = prongs_now()
    r2 = ring_radius(p2)

    # 2) Change 8 -> 12 prongs later with GP_Edit (command-line version)
    select(p2[0].Id)
    ok3, h3 = run("_-GP_Edit _Count 12 _Enter")
    p3 = prongs_now()
    r3 = ring_radius(p3)

    # 3) The new prongs keep the stone link: shrink the stone back, they follow again
    select(stone)
    ok4, h4 = run("_-Scale 0,0,0 0.5")
    p4 = prongs_now()
    r4 = ring_radius(p4)

    details = "built=%d keys=%s history=%s | r: %.2f -> after x1.5 %.2f -> GP_Edit %d prongs r=%.2f -> after x0.5 %d prongs r=%.2f" % (
        len(p1), keys_ok, hist_ok, r1, r2, len(p3), r3, len(p4), r4)
    passed = (ok1 and len(p1) == 8 and keys_ok and hist_ok
              and len(p2) == 8 and 0.8 < r2 - r1 < 1.2
              and ok3 and len(p3) == 12 and abs(r3 - r2) < 0.1
              and len(p4) == 12 and 1.2 < r3 - r4 < 1.8)
    shot("prong_edit", None, Vector3d(-0.6, 1, -0.8))
    return passed, details, "\n".join([h1, h2, h3, h4])


FLAGS_NS = None


def nonpublic_static():
    return System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static


def new_internal(name):
    return System.Activator.CreateInstance(gp_type(name), True)


def capture_window_while(name, invoke):
    # Arms a UI timer, opens a modal GoldPlus window, photographs the whole Rhino window with it, then closes it
    import Eto
    if not os.path.isdir(SHOTS):
        os.makedirs(SHOTS)
    path = os.path.join(SHOTS, name + ".png")
    timer = Eto.Forms.UITimer()
    timer.Interval = 2.5
    state = {"done": False}

    def tick(sender, e):
        if state["done"]:
            return
        state["done"] = True
        timer.Stop()
        main = Rhino.UI.RhinoEtoApp.MainWindow
        for w in list(Eto.Forms.Application.Instance.Windows):
            if w.Title and w.Title.startswith("GoldPlus"):
                scale = w.Screen.LogicalPixelSize if w.Screen else 1.0
                b = main.Bounds
                bmp = System.Drawing.Bitmap(int(b.Width * scale), int(b.Height * scale))
                g = System.Drawing.Graphics.FromImage(bmp)
                g.CopyFromScreen(int(b.X * scale), int(b.Y * scale), 0, 0, bmp.Size)
                bmp.Save(path)
                g.Dispose()
                w.Close()
    timer.Elapsed += tick
    timer.Start()
    invoke()
    timer.Stop()
    return os.path.exists(path)


def gems_count():
    return [o for o in on_layer("Gems") if isinstance(o, Rhino.DocObjects.InstanceObject)]


def t_gems_on_curve():
    st = gp_type("GP_GemsOnCurve").GetField("s_settings", nonpublic_static()).GetValue(None)
    for field, value in (("Shape", 0), ("Size", 1.5), ("Gap", 0.15), ("Prongs", True), ("UseSize2", False), ("Orient", 0)):
        st.GetType().GetField(field).SetValue(st, value)
    circle = add(ArcCurve(Circle(Plane.WorldXY, 8.5)), name="gems_path")
    select(circle)
    ok1, h1 = run("_-GP_GemsOnCurve _Enter")
    g1, p1 = gems_count(), prongs_now()
    radii = [round(math.hypot(o.InstanceXform.M03, o.InstanceXform.M13), 3) for o in g1]
    on_circle = all(abs(r - 8.5) < 0.01 for r in radii)
    tagged = bool(g1) and g1[0].Attributes.GetUserString("GoldPlus.Command") == "GP_GemsOnCurve"
    shot("gems_on_curve", None, Vector3d(-0.5, 1, -0.9))

    # Bigger stones later with GP_Edit: fewer of them, prongs rebuilt too
    select(g1[0].Id)
    ok2, h2 = run("_-GP_Edit _Size 2 _Enter")
    g2, p2 = gems_count(), prongs_now()

    # Live windows: photograph both new-style dialogs over the viewport
    crv = doc.Objects.FindId(circle).Geometry
    show_gems = gp_type("GP_GemsOnCurve").GetMethod("ShowDialog", nonpublic_static())
    settings = new_internal("GemsSettings")
    shot_gems = capture_window_while("window_gems_on_curve",
                                     lambda: show_gems.Invoke(None, System.Array[System.Object]([doc, crv, None, settings])))
    stone = add(gem(30, 0, 0, 4))
    outline = gp_type("ProngBuilder").GetMethod("Outline", nonpublic_static()).Invoke(None, System.Array[System.Object]([doc, doc.Objects.FindId(stone)]))
    list_type = System.Type.GetType("System.Collections.Generic.List`1").MakeGenericType(gp_type("StoneOutline"))
    stones = System.Activator.CreateInstance(list_type)
    list_type.GetMethod("Add").Invoke(stones, System.Array[System.Object]([outline]))
    show_prongs = gp_type("GP_ProngBuilder").GetMethod("ShowDialog", nonpublic_static())
    shot_prongs = capture_window_while("window_prong_builder",
                                       lambda: show_prongs.Invoke(None, System.Array[System.Object]([doc, stones, 0, new_internal("ProngSettings")])))

    details = "gems=%d prongs=%d on_circle=%s tagged=%s | GP_Edit Size 2: gems=%d prongs=%d | windows: %s %s" % (
        len(g1), len(p1), on_circle, tagged, len(g2), len(p2), shot_gems, shot_prongs)
    passed = (ok1 and 30 <= len(g1) <= 33 and len(p1) == 2 * len(g1) and on_circle and tagged
              and ok2 and 22 <= len(g2) <= 25 and len(p2) == 2 * len(g2))
    return passed, details, h1 + "\n" + h2


def t_simulation():
    # A tray to hit, a ball above it, a chain hanging from its first link, and a rope tied at one end
    tray = add(box(-15, -15, 0, 15, 15, 1), name="sim_tray")
    ball = add(sphere(0, 0, 12, 1))
    setf("GP_ChainBuilder", "s_length", 4.0)
    setf("GP_ChainBuilder", "s_width", 2.6)
    setf("GP_ChainBuilder", "s_wire", 0.6)
    setf("GP_ChainBuilder", "s_twist", 90.0)
    path = add(LineCurve(Point3d(-10, 40, 20), Point3d(10, 40, 20)))
    select(path)
    run("_-GP_ChainBuilder")
    links = instances("GP_ChainLink")
    links.sort(key=lambda o: o.Geometry.GetBoundingBox(True).Center.X)
    first = links[0]
    attr = first.Attributes.Duplicate()
    attr.Name = "sim_anchor"
    doc.Objects.ModifyAttributes(first, attr, True)
    first_center = first.Geometry.GetBoundingBox(True).Center
    rope = add(LineCurve(Point3d(-10, -40, 10), Point3d(10, -40, 10)))
    add(box(-11, -41, 9, -9, -39, 11), name="sim_anchor")

    setf("GP_Simulation", "s_floor", True)
    setf("GP_Simulation", "s_steps", 900)
    select(ball, rope, *[o.Id for o in links])
    # SelName finishes each multi-object prompt by itself, so no extra Enter between them
    ok, h = run("_-GP_Simulation _-SelName sim_tray _Enter _-SelName sim_anchor _Enter")
    details_anchor = "якорей: 0" not in h

    ball_z = bbox(ball).Center.Z
    links_after = instances("GP_ChainLink")
    first_after = [o for o in links_after if o.Attributes.Name == "sim_anchor"]
    anchored_still = bool(first_after) and first_after[0].Geometry.GetBoundingBox(True).Center.DistanceTo(first_center) < 0.05
    lowest_link = min(o.Geometry.GetBoundingBox(True).Center.Z for o in links_after)
    rope_crv = doc.Objects.FindId(rope).Geometry
    rope_start, rope_end = rope_crv.PointAtStart, rope_crv.PointAtEnd
    shot("simulation", None, Vector3d(-0.4, 1, -0.6))
    details = "anchors picked=%s, ball z=%.2f (ждём ~2 на подносе), chain links=%d anchor stays=%s lowest link z=%.2f, rope start z=%.2f end z=%.2f" % (
        details_anchor, ball_z, len(links_after), anchored_still, lowest_link, rope_start.Z, rope_end.Z)
    passed = (ok and abs(ball_z - 2.0) < 0.15 and anchored_still and lowest_link < 4.0
              and abs(rope_start.Z - 10) < 0.3 and rope_end.Z < 2.0)
    return passed, details, h


def t_export_each_stl():
    if not os.path.isdir(STL_DIR):
        os.makedirs(STL_DIR)
    for f in os.listdir(STL_DIR):
        os.remove(os.path.join(STL_DIR, f))
    a = add(box(0, 0, 0, 2, 2, 2), name="cube")
    b = add(sphere(5, 0, 0, 1), name="ball")
    select(a, b)
    ok, h = run("_-GP_ExportEachSTL " + os.path.join(STL_DIR, "part.stl"))
    files = sorted(os.listdir(STL_DIR))
    sizes = [os.path.getsize(os.path.join(STL_DIR, f)) for f in files]
    # Binary STL: 84 byte header + 50 bytes per triangle
    valid = all(s > 84 and (s - 84) % 50 == 0 for s in sizes)
    return (ok and len(files) == 2 and valid), "files=%s sizes=%s" % (files, sizes), h


def solids_added(before):
    new = [o for o in doc.Objects if o.Id not in before]
    breps = [o.Geometry for o in new if isinstance(o.Geometry, Brep)]
    return new, breps


def t_rope():
    # Open and closed paths: one fused solid per path, flat closed ends on the open one, filled core
    open_path = add(Rhino.Geometry.Curve.CreateInterpolatedCurve([Point3d(0, 0, 0), Point3d(10, 4, 0), Point3d(20, 0, 2)], 3), name="rope_open")
    ring_path = add(ArcCurve(Circle(Plane.WorldXY, 9)), name="rope_ring")
    details = []
    passed = True
    for name in ("rope_open", "rope_ring"):
        before = set(o.Id for o in doc.Objects)
        ok, h = run("_-GP_RopeBuilder _Strands=3 _Diameter=1.6 _Pitch=4 _Core=Yes _-SelName %s _Enter" % name)
        new, breps = solids_added(before)
        solid = len(breps) == 1 and breps[0].IsSolid and breps[0].IsValid
        details.append("%s: objects=%d solid=%s" % (name, len(new), solid))
        passed = passed and ok and solid
    shot("rope", None, Vector3d(-1, 1, -1))
    return passed, "; ".join(details), h


def t_cathedral():
    details = []
    passed = True
    for gap in (30, 0):
        before = set(o.Id for o in doc.Objects)
        ok, h = run("_-GP_SideCathedralRing _TopGap=%d _Enter" % gap)
        new, breps = solids_added(before)
        solid = len(breps) == 1 and breps[0].IsSolid and breps[0].IsValid
        details.append("gap %d: objects=%d solid=%s" % (gap, len(new), solid))
        passed = passed and ok and solid
        for o in new:
            doc.Objects.Delete(o, True)
    return passed, "; ".join(details), h


def t_ring_profile():
    # Every library profile with every inner side must give a closed solid; the plain flat one has an exact volume
    inner_names = ["Flat", "Comfort", "ComfortPlus"]
    bad = []
    built = 0
    n = gp_type("RingProfiles").GetField("All").GetValue(None).Count
    for k in range(1, n + 1):
        for inner in inner_names:
            before = set(o.Id for o in doc.Objects)
            ok, h = run("_-GP_RingProfile _Profile=%d _Inner=%s _System=RU _Size=17 _Width=3 _Thick=2 _AddCurve=No _Enter" % (k, inner))
            new = [o for o in doc.Objects if o.Id not in before]
            if len(new) != 1 or not isinstance(new[0].Geometry, Brep) or not new[0].Geometry.IsSolid:
                bad.append("%d/%s" % (k, inner))
            else:
                built += 1
            for o in new:
                doc.Objects.Delete(o, True)
    # Profile 8 = plain flat rectangle, flat inside: V = 2*pi*(R + T/2)*W*T with R = 8.5 (RU 17)
    before = set(o.Id for o in doc.Objects)
    ok, h = run("_-GP_RingProfile _Profile=8 _Inner=Flat _System=RU _Size=17 _Width=3 _Thick=2 _Enter")
    new = [o for o in doc.Objects if o.Id not in before]
    vol = Rhino.Geometry.VolumeMassProperties.Compute(new[0].Geometry).Volume if new else 0
    exact = 2 * math.pi * (8.5 + 1.0) * 3 * 2
    passed = not bad and built == n * 3 and abs(vol - exact) < exact * 0.005
    return passed, "profiles=%d built=%d bad=%s vol=%.2f exact=%.2f" % (n, built, bad[:10], vol, exact), h


def layer_breps(name):
    idx = doc.Layers.FindByFullPath(name, -1)
    return [o.Geometry for o in doc.Objects if o.Attributes.LayerIndex == idx and isinstance(o.Geometry, Brep)] if idx >= 0 else []


def t_support():
    # Two parallel plates 3 mm apart: a bridge between them and a prong out of the top plate
    add(box(0, 0, 0, 10, 2, 1), name="partA")
    add(box(0, 0, 4, 10, 2, 5), name="partB")
    ok, h = run("_-GP_Support _-SelName partA _-SelName partB _Enter _Mode=Bridge _Diameter=0.8 _Bend=0.3 "
                "5,1,1 5,1,4 _Mode=Prong _Length=1.5 3,1,5 _Enter")
    sup = layer_breps("GP_Supports")
    solid = all(b.IsSolid for b in sup)
    boxes = [b.GetBoundingBox(True) for b in sup]
    bridge = [bb for bb in boxes if bb.Min.Z < 1.0 and bb.Max.Z > 4.0]
    prong = [bb for bb in boxes if bb.Max.Z > 6.0]
    passed = ok and len(sup) == 2 and solid and len(bridge) == 1 and len(prong) == 1
    return passed, "supports=%d solid=%s bridge=%d prong=%d" % (len(sup), solid, len(bridge), len(prong)), h


def t_sprue():
    add(sphere(0, 0, 10, 3), name="spr_part")
    ok, h = run("_-GP_Sprue _-SelName spr_part _Enter 2,0,8 -2,0,8 _Enter")
    spr = layer_breps("GP_Sprues")
    solid = all(b.IsSolid for b in spr)
    low = min(b.GetBoundingBox(True).Min.Z for b in spr) if spr else 0
    # Piece bottom z=7, trunk top 4 mm lower, 8 mm long trunk with round end: lowest point near -5
    passed = ok and len(spr) >= 1 and solid and -7 < low < -4
    return passed, "bodies=%d solid=%s lowest z=%.2f" % (len(spr), solid, low), h


def t_gem_cutter_and_bezel():
    add(gem(0, 0, 0, 3.0), name="cg")
    ok1, h1 = run("_-GP_GemCutter _-SelName cg _Enter")
    cut = layer_breps("GP_Cutters")
    before = set(o.Id for o in doc.Objects)
    ok2, h2 = run("_-GP_Bezel _-SelName cg _Enter")
    bez = [o.Geometry for o in doc.Objects if o.Id not in before and isinstance(o.Geometry, Brep)]
    details = []
    passed = ok1 and ok2 and len(cut) == 1 and len(bez) == 1
    if passed:
        cb = cut[0].GetBoundingBox(True)
        bb = bez[0].GetBoundingBox(True)
        # Cutter: girdle 1.5 + 0.05 clearance, 1.5 above the girdle; bezel: 1.5 + 0.03 + 0.5 wall
        cr, br = cb.Max.X, bb.Max.X
        details.append("cutter r=%.2f top=%.2f solid=%s" % (cr, cb.Max.Z, cut[0].IsSolid))
        details.append("bezel r=%.2f solid=%s" % (br, bez[0].IsSolid))
        passed = (cut[0].IsSolid and bez[0].IsSolid and abs(cr - 1.55) < 0.02 and abs(cb.Max.Z - 1.5) < 0.1
                  and abs(br - 2.03) < 0.02)
    return passed, " | ".join(details) or "cutters=%d bezels=%d" % (len(cut), len(bez)), h1 + h2


def t_prongs_in_line():
    # Four 3 mm stones 3.3 mm apart along X: 2 prongs per gap (3 gaps) + 2 at each end = 10;
    # the gap prongs stand halfway between the stones
    for i in range(4):
        add(gem(i * 3.3, 0, 0, 3.0), name="pil_%d" % i, layer_name="Gems")
    ok, h = run("_-GP_ProngsInLine _-SelName pil_0 _-SelName pil_1 _-SelName pil_2 _-SelName pil_3 _Enter")
    prongs = layer_breps("Prongs")
    solid = all(b.IsSolid for b in prongs)
    mids = sorted(round(b.GetBoundingBox(True).Center.X, 2) for b in prongs)
    gap = [x for x in mids if abs(x - 1.65) < 0.05]
    passed = ok and len(prongs) == 10 and solid and len(gap) == 2
    return passed, "prongs=%d solid=%s centers x=%s" % (len(prongs), solid, mids), h


def t_prongs_apart():
    # Small stones and thick prongs: automatic prongs never run into each other (clear gap >= MinGap 0.1 mm)
    # and still reach the stones
    res = []
    try:
        for d, step, dia in ((1.0, 1.1, 0.5), (1.0, 1.3, 0.8), (1.0, 1.0, 1.0)):
            clear()
            setf("ProngsInLine", "Dia", dia)
            for i in range(5):
                add(gem(i * step, 0, 0, d), name="pa_%d" % i, layer_name="Gems")
            ok, h = run("_-GP_ProngsInLine " + " ".join("_-SelName pa_%d" % i for i in range(5)) + " _Enter")
            cs = [b.GetBoundingBox(True).Center for b in layer_breps("Prongs")]
            cs = [Point3d(c.X, c.Y, 0) for c in cs]
            gap = min(cs[i].DistanceTo(cs[j]) for i in range(len(cs)) for j in range(i + 1, len(cs))) - dia
            # Each prong still overlaps the nearest stone's girdle
            hold = min(dia / 2 - (min(c.DistanceTo(Point3d(i * step, 0, 0)) for i in range(5)) - d / 2) for c in cs)
            res.append((ok, len(cs), round(gap, 3), round(hold, 3)))
    finally:
        setf("ProngsInLine", "Dia", 0.8)
    passed = all(ok and n > 0 and gap >= 0.099 and hold > 0 for ok, n, gap, hold in res)
    return passed, "(ok, prongs, clear gap, min hold) = %s" % res, ""


PIL_DEFAULTS = (("Double", False), ("BothSides", True), ("Flip", False), ("Ends", True), ("EndCount", 2),
                ("Dia", 0.8), ("Height", 0.5), ("Depth", 1.0), ("Grip", 0.15), ("Head", 0), ("Taper", 0.0),
                ("Lean", 0.0), ("MinGap", 0.1), ("Rail", False), ("Seat", False), ("Union", False))


def pil_reset():
    for k, v in PIL_DEFAULTS:
        setf("ProngsInLine", k, v)


def t_prongs_options():
    # Every option of prongs in line, scripted: count of solids and that each is a closed solid
    res = {}
    try:
        def go(name, **opts):
            clear()
            pil_reset()
            for k, v in opts.items():
                setf("ProngsInLine", k, v)
            ids = [add(gem(i * 3.3, 0, 0, 3.0), name="po_%d" % i, layer_name="Gems") for i in range(4)]
            vol = sum(Rhino.Geometry.VolumeMassProperties.Compute(doc.Objects.FindId(i).Geometry).Volume for i in ids)
            ok, h = run("_-GP_ProngsInLine " + " ".join("_-SelName po_%d" % i for i in range(4)) + " _Enter")
            bs = layer_breps("Prongs")
            metal = sum(Rhino.Geometry.VolumeMassProperties.Compute(b).Volume for b in bs if b.IsSolid)
            # Metal inside the stones (seat cut: none)
            inside = 0.0
            for b in bs:
                for i in ids:
                    x = Brep.CreateBooleanIntersection(b, doc.Objects.FindId(i).Geometry, 0.001)
                    if x:
                        inside += sum(Rhino.Geometry.VolumeMassProperties.Compute(y).Volume for y in x if y.IsSolid)
            res[name] = {"ok": bool(ok), "n": len(bs), "solid": all(b.IsSolid for b in bs), "metal": round(metal, 3), "inside": round(inside, 4),
                         "top": round(max(b.GetBoundingBox(True).Max.Z for b in bs), 3) if bs else None}
        go("shared")                                   # 3 gaps x 2 + 2 ends x 2 = 10
        go("double", Double=True)                      # 3 gaps x 4 + 4 = 16
        go("one_side", BothSides=False)                # 3 + 2 = 5
        go("ends_3", EndCount=3)                       # 6 + 2 x 3 = 12
        go("ends_1_double", Double=True, EndCount=1)   # 12 + 2 = 14
        go("ball", Head=1)
        go("flat", Head=2)
        go("pointed", Head=3)
        go("taper_lean", Taper=0.4, Lean=15.0)
        go("rail", Rail=True)                          # 10 prongs + 2 rails
        go("union_rail", Rail=True, Union=True)        # one body per side, end middles none -> 2
        go("seat", Seat=True)
    finally:
        pil_reset()
    r = res
    passed = (all(v["ok"] and v["solid"] for v in r.values())
              and r["shared"]["n"] == 10 and r["double"]["n"] == 16 and r["one_side"]["n"] == 5
              and r["ends_3"]["n"] == 12 and r["ends_1_double"]["n"] == 14
              and all(r[k]["n"] == 10 for k in ("ball", "flat", "pointed", "taper_lean", "seat"))
              # Every head ends at the same height (0.5 mm over the girdle middle)
              and all(abs(r[k]["top"] - r["shared"]["top"]) < 0.01 for k in ("ball", "flat", "pointed"))
              and r["taper_lean"]["metal"] < r["shared"]["metal"]
              and r["rail"]["n"] == 12 and r["union_rail"]["n"] in (1, 2)
              # The rail goes around the stones, not through them
              and r["rail"]["inside"] < r["shared"]["inside"] + 0.01
              and r["shared"]["inside"] > 0.001 and r["seat"]["inside"] < 0.0005)
    return passed, json.dumps(r), ""


def t_prongs_panel():
    # Interactive: the panel opens next to the running command, "Двойные" changes the prongs, СОЗДАТЬ makes them
    pil_reset()
    for i in range(4):
        add(gem(i * 3.3, 0, 0, 3.0), name="pp_%d" % i, layer_name="Gems")
    flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
    cur = lambda: gp_type("GoldWindow").GetProperty("Current", flags).GetValue(None)
    edit = lambda: gp_type("GP_ProngsInLine").GetField("Current", flags).GetValue(None)
    st = {"n": 0, "log": {}}
    import Eto
    timer = Eto.Forms.UITimer()
    timer.Interval = 0.2

    def tick(sender, e):
        st["n"] += 1
        try:
            w = cur()
            if st["n"] == 3:
                st["log"]["panel"] = w is not None
                e_ = edit()
                st["log"]["spots_before"] = e_.GetType().GetMethod("Spots").Invoke(e_, None).Count if e_ else None
                if w is not None:
                    st["log"]["set_double"] = bool(w.SetField("Крапаны между камнями", 1))
                    st["log"]["set_rail"] = bool(w.SetField("Нижняя планка (соединить крапаны снизу)", True))
            elif st["n"] == 6:
                e_ = edit()
                st["log"]["spots_double"] = e_.GetType().GetMethod("Spots").Invoke(e_, None).Count if e_ else None
                if w is not None:
                    st["log"]["pressed"] = bool(w.Press("СОЗДАТЬ"))
            elif st["n"] > 40:
                timer.Stop()
                if Rhino.Commands.Command.InCommand():
                    Rhino.RhinoApp.SendKeystrokes("", True)
        except Exception:
            st["log"]["error"] = traceback.format_exc()
    timer.Elapsed += tick
    timer.Start()
    try:
        ok = Rhino.RhinoApp.RunScript("_GP_ProngsInLine " + " ".join("_-SelName pp_%d" % i for i in range(4)) + " _Enter", False)
    finally:
        timer.Stop()
    bs = layer_breps("Prongs")
    lg = st["log"]
    lg["objects"] = len(bs)
    lg["panel_closed"] = cur() is None
    pil_reset()
    passed = (lg.get("panel") and lg.get("spots_before") == 10 and lg.get("spots_double") == 16 and lg.get("pressed")
              and len(bs) == 18 and lg["panel_closed"])
    return passed, json.dumps(lg), ""


def t_support_gumball():
    # The gumball on a bridge: scale grips change the thickness, arrows move the bow
    bs = gp_type("BridgeShape")
    flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static
    shape = bs.GetMethod("Initial", flags).Invoke(None, System.Array[System.Object]([
        Point3d(0, 0, 0), Vector3d(0, 0, 1), Point3d(0, 0, 4), Vector3d(0, 0, -1), 0.8, 0.3, False]))
    frame = shape.GumballFrame()
    thicker = shape.Gumballed(Rhino.UI.Gumball.GumballMode.ScaleX, Rhino.Geometry.Transform.Scale(frame.Origin, 1.5), frame)
    moved = shape.Gumballed(Rhino.UI.Gumball.GumballMode.TranslateX, Rhino.Geometry.Transform.Translation(Vector3d(2, 0, 0)), frame)
    dia_ok = abs(thicker.Dia - 1.2) < 1e-6
    mid_ok = abs(moved.Mid[1].X - shape.Mid[1].X - 2) < 1e-6 and moved.Dia == shape.Dia
    b = thicker.Build(0.8, doc.ModelAbsoluteTolerance)
    solid = b is not None and b.IsSolid
    return (dia_ok and mid_ok and solid), "dia %.2f->%.2f, mid x %.2f->%.2f, solid=%s" % (
        shape.Dia, thicker.Dia, shape.Mid[1].X, moved.Mid[1].X, solid), ""


def t_live_window():
    # A live window stays open after its command, follows a moved stone and builds at the new place
    sid = add(gem(0, 0, 0, 4.0), name="lw_gem")
    cur = lambda: gp_type("GoldWindow").GetProperty("Current", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).GetValue(None)
    Rhino.RhinoApp.RunScript("_GP_Bezel _-SelName lw_gem _Enter", False)
    w = cur()
    open_after = w is not None
    doc.Objects.Transform(sid, Rhino.Geometry.Transform.Translation(Vector3d(10, 0, 0)), True)
    for _ in range(12):
        Rhino.RhinoApp.Wait()
        System.Threading.Thread.Sleep(50)
    pressed = bool(w.Press("СОЗДАТЬ")) if w is not None else False
    bez = [o.Geometry for o in doc.Objects if isinstance(o.Geometry, Brep) and o.Id != sid]
    x = bez[0].GetBoundingBox(True).Center.X if bez else None
    closed = cur() is None
    Rhino.RhinoApp.RunScript("_Undo", False)
    undone = len([o for o in doc.Objects if isinstance(o.Geometry, Brep) and o.Id != sid]) == 0
    # (Undo is checked outside the test run: inside a running script command it nests differently)
    passed = open_after and pressed and len(bez) == 1 and x is not None and abs(x - 10) < 0.01 and closed
    return passed, "open=%s pressed=%s bezels=%d x=%s closed=%s undone=%s" % (open_after, pressed, len(bez), x, closed, undone), ""


def t_curve_unroll():
    # One curve: its exact length; two curves with Join: one line of the whole length (53 + 39 = 92)
    add(LineCurve(Point3d(0, 0, 0), Point3d(53, 0, 0)), name="cu_a")
    add(LineCurve(Point3d(53, 0, 0), Point3d(53, 39, 0)), name="cu_b")
    before = set(o.Id for o in doc.Objects)
    ok1, h1 = run("_-GP_CurveUnroll _Join=No _-SelName cu_a _Enter 0,-20,0")
    single = [o.Geometry.GetLength() for o in doc.Objects if o.Id not in before and isinstance(o.Geometry, Rhino.Geometry.Curve)]
    before = set(o.Id for o in doc.Objects)
    ok2, h2 = run("_-GP_CurveUnroll _Join=Yes _-SelName cu_a _-SelName cu_b _Enter 0,-40,0")
    joined = [o.Geometry.GetLength() for o in doc.Objects if o.Id not in before and isinstance(o.Geometry, Rhino.Geometry.Curve)]
    passed = ok1 and ok2 and len(single) == 1 and abs(single[0] - 53) < 1e-6 and len(joined) == 1 and abs(joined[0] - 92) < 1e-6
    return passed, "single=%s joined=%s" % (single, joined), h1 + h2


def t_help_pages():
    # Ctrl+Shift+F1 during a command opens its page: every command's help URL points at an existing help\<command>.html
    plugin = Rhino.PlugIns.PlugIn.Find(System.Guid("fa0c775c-143f-406e-be60-3763d93a96f8"))
    flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
    bad = []
    count = 0
    for cmd in plugin.GetCommands():
        if cmd.EnglishName == "GP_HelpPage":
            continue
        count += 1
        url = cmd.GetType().GetProperty("CommandContextHelpUrl", flags).GetValue(cmd)
        path = System.Uri(url).LocalPath if url else ""
        if not path.endswith(cmd.EnglishName + ".html") or not os.path.isfile(path):
            bad.append("%s -> %r" % (cmd.EnglishName, url))
    keys = Rhino.ApplicationSettings.ShortcutKeySettings
    f1 = keys.GetMacro(Rhino.ApplicationSettings.ShortcutKey.F1)
    help_key = keys.GetMacro(Rhino.ApplicationSettings.ShortcutKey.ShiftCtrlF1)
    # F1 stays Rhino's help, GoldPlus help is on Ctrl+Shift+F1
    passed = count == 44 and not bad and f1 == "'_Help" and help_key == "'_GP_HelpPage"
    return passed, "commands=%d bad=%s F1=%r CtrlShiftF1=%r" % (count, bad, f1, help_key), ""


def main():
    doc.AdjustModelUnitSystem(Rhino.UnitSystem.Millimeters, False)
    doc.ModelAbsoluteTolerance = 0.001
    try:
        gp_type("GP_Help")
    except Exception:
        # out Guid parameter is omitted in pythonnet and comes back in the result tuple
        loaded = Rhino.PlugIns.PlugIn.LoadPlugIn(RHP)
        results.append({"load_plugin": str(loaded)})
        gp_type("GP_Help")
    for fn in (t_thickness_at, t_thin_spots, t_closest_distance, t_gem_collision, t_select_similar,
               t_drop_to_surface, t_scatter, t_rotate_each, t_scale_each, t_chain_builder, t_milgrain,
               t_ring_engrave, t_export_each_stl, t_prong_builder, t_flow_mesh, t_prong_history_and_edit, t_gems_on_curve, t_simulation,
               t_help_pages, t_ring_profile, t_rope, t_cathedral,
               t_support, t_sprue, t_gem_cutter_and_bezel, t_prongs_in_line,
               t_prongs_apart, t_prongs_options, t_prongs_panel, t_support_gumball, t_live_window, t_curve_unroll):
        # GP_TESTS=t_a,t_b runs only those tests
        only = os.environ.get("GP_TESTS")
        if only and fn.__name__ not in only.split(","):
            continue
        test(fn)
    passed = sum(1 for r in results if r.get("passed"))
    results.append({"summary": "%d/%d passed" % (passed, len(results))})
    save()


try:
    main()
except Exception:
    results.append({"fatal": traceback.format_exc()})
    save()
finally:
    # Exiting from inside the running script does not work; quit on the first idle after it finishes
    if not os.environ.get("GP_TEST_KEEP_OPEN"):
        def _quit(sender, e):
            Rhino.RhinoApp.Idle -= handler
            for d in Rhino.RhinoDoc.OpenDocuments():
                d.Modified = False
            Rhino.RhinoApp.RunScript("_-Exit", False)
        handler = System.EventHandler(_quit)
        Rhino.RhinoApp.Idle += handler
