#! python2
# GoldPlus length measure for Matrix 9 (Rhino 5) and newer Rhino (IronPython 2.7): the GP_CurveUnroll command as a script.
# Uses only calls that exist since Rhino 5.
# Text is English only (Cyrillic can show as garbage in the Rhino 5 command line).
# Picks curves or edges (a ring circle, a shank edge...), prints each length in mm and lays the
# lengths out as straight lines with a text dot, under each other from a picked point.
import Rhino
import scriptcontext as sc
from Rhino.Input import GetResult
from Rhino.Input.Custom import GetObject, OptionDouble, OptionToggle
from Rhino.DocObjects import ObjectType


def to_mm(doc):
    return Rhino.RhinoMath.UnitScale(doc.ModelUnitSystem, Rhino.UnitSystem.Millimeters)


def cplane(doc):
    view = doc.Views.ActiveView
    return view.ActiveViewport.ConstructionPlane() if view else Rhino.Geometry.Plane.WorldXY


def main():
    doc = sc.doc
    mm = to_mm(doc)
    spacing = OptionDouble(3.0, 0.0, 10000.0)
    labels = OptionToggle(True, "No", "Yes")

    go = GetObject()
    go.SetCommandPrompt("Select curves or edges to measure")
    go.GeometryFilter = ObjectType.Curve | ObjectType.EdgeFilter
    go.SubObjectSelect = True
    go.GroupSelect = True
    go.EnablePreSelect(True, True)
    go.DeselectAllBeforePostSelect = False
    while True:
        go.ClearCommandOptions()
        go.AddOptionDouble("Spacing", spacing)
        go.AddOptionToggle("Labels", labels)
        r = go.GetMultiple(1, 0)
        if r == GetResult.Option:
            continue
        if r != GetResult.Object:
            return
        break

    curves = []
    for i in range(go.ObjectCount):
        c = go.Object(i).Curve()
        if c is not None:
            curves.append(c)
    if not curves:
        return

    total = 0.0
    for i, c in enumerate(curves):
        length = c.GetLength()
        total += length
        print("Curve {0}: {1:.3f} mm".format(i + 1, length * mm))
    if len(curves) > 1:
        print("Total length: {0:.3f} mm".format(total * mm))

    gp = Rhino.Input.Custom.GetPoint()
    gp.SetCommandPrompt("Start point for straight lines (Enter = measure only, no lines)")
    gp.AcceptNothing(True)
    if gp.Get() != GetResult.Point:
        return
    plane = cplane(doc)
    origin = gp.Point()
    step = spacing.CurrentValue / mm  # spacing is in mm

    for i, c in enumerate(curves):
        length = c.GetLength()
        a = origin - plane.YAxis * step * i
        b = a + plane.XAxis * length
        doc.Objects.AddLine(a, b)
        if labels.CurrentValue:
            doc.Objects.AddTextDot("{0:.2f} mm".format(length * mm), (a + b) / 2)
    doc.Views.Redraw()


main()
