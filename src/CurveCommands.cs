using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    // Each selected curve becomes a straight line of the same length (handy for wire, chain and ring-band lengths)
    [Guid("b2d76f4a-3e48-4914-a657-e02baefcf0fc")]
    public class GP_CurveUnroll : GoldCommand
    {
        static bool s_join = false;

        public override string EnglishName { get { return "GP_CurveUnroll"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var spacing = new OptionDouble(3.0, 0.0, 10000.0);
            var labels = new OptionToggle(true, "No", "Yes");
            var join = new OptionToggle(s_join, "No", "Yes");

            var go = new GetObject();
            go.SetCommandPrompt("Выберите кривые или рёбра для развёртки");
            go.GeometryFilter = ObjectType.Curve | ObjectType.EdgeFilter;
            go.SubObjectSelect = true;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            while (true)
            {
                go.ClearCommandOptions();
                go.AddOptionDouble("Spacing", ref spacing);
                go.AddOptionToggle("Labels", ref labels);
                go.AddOptionToggle("Join", ref join);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option) continue;
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }

            if (mode == RunMode.Interactive)
            {
                // Window: spacing and labels; the straight lines are shown under the selection with their lengths
                var crvs = new List<Curve>();
                var sel = BoundingBox.Empty;
                for (int i = 0; i < go.ObjectCount; i++)
                {
                    var c = go.Object(i).Curve();
                    if (c == null) continue;
                    crvs.Add(c);
                    sel.Union(c.GetBoundingBox(true));
                }
                double mmw = Util.ToMm(doc);
                var cp = Util.ActiveCPlane(doc);
                var w = new GoldWindow("развёртка кривой", "Развернуть кривую в прямую");
                w.Section("Линии");
                var fSp = w.Number("Расстояние между линиями", spacing.CurrentValue, 0, 10000, 2, 0.5, 0, 10);
                var fLab = w.Toggle("Подписать длину", labels.CurrentValue);
                // A shank or outline made of several curves: one line of the whole length
                var fJoin = w.Toggle("Одной линией — общая длина всех выбранных", crvs.Count > 1 && join.CurrentValue);
                w.OnInfo(() =>
                {
                    double total0 = crvs.Sum(c => c.GetLength()) * mmw;
                    if (crvs.Count == 1) return string.Format("Длина: {0:0.00} мм", total0);
                    return string.Format("Выбрано кривых: {0}. ОБЩАЯ ДЛИНА: {1:0.00} мм\n", crvs.Count, total0)
                        + string.Join("\n", crvs.Select((c, i) => string.Format("  кривая {0}: {1:0.00} мм", i + 1, c.GetLength() * mmw)));
                });
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    var o = sel.IsValid ? new Point3d(sel.Min.X, sel.Min.Y, sel.Min.Z) - cp.YAxis * (5 / mmw) : cp.Origin;
                    if (fJoin.Value)
                    {
                        double all = crvs.Sum(c => c.GetLength());
                        set.Curves.Add(new LineCurve(o, o + cp.XAxis * all));
                        if (fLab.Value) set.Dots.Add(new TextDot(string.Format("{0:0.##} мм", all * mmw), o + cp.XAxis * (all / 2)));
                        return set;
                    }
                    for (int i = 0; i < crvs.Count; i++)
                    {
                        var a = o - cp.YAxis * fSp.Value * i;
                        var b = a + cp.XAxis * crvs[i].GetLength();
                        set.Curves.Add(new LineCurve(a, b));
                        if (fLab.Value) set.Dots.Add(new TextDot(string.Format("{0:0.##} мм", crvs[i].GetLength() * mmw), (a + b) / 2));
                    }
                    return set;
                });
                if (!w.Run(doc)) return Result.Cancel;
                spacing = new OptionDouble(fSp.Value, 0.0, 10000.0);
                labels = new OptionToggle(fLab.Value, "No", "Yes");
                join = new OptionToggle(fJoin.Value, "No", "Yes");
            }
            s_join = join.CurrentValue;

            Point3d basePt;
            var rc = RhinoGet.GetPoint("Точка начала линий", false, out basePt);
            if (rc != Result.Success) return rc;

            var plane = Util.ActiveCPlane(doc);
            plane.Origin = basePt;
            double mm = Util.ToMm(doc);
            double total = 0;
            if (s_join && go.ObjectCount > 1)
            {
                for (int i = 0; i < go.ObjectCount; i++) { var c = go.Object(i).Curve(); if (c != null) total += c.GetLength(); }
                var end = plane.Origin + plane.XAxis * total;
                doc.Objects.AddLine(plane.Origin, end);
                if (labels.CurrentValue) doc.Objects.AddTextDot(string.Format("{0:0.##} мм", total * mm), (plane.Origin + end) / 2);
                RhinoApp.WriteLine("Общая длина {0} кривых: {1:0.###} мм", go.ObjectCount, total * mm);
                doc.Views.Redraw();
                return Result.Success;
            }

            for (int i = 0; i < go.ObjectCount; i++)
            {
                var crv = go.Object(i).Curve();
                if (crv == null) continue;
                double len = crv.GetLength();
                total += len;
                var a = plane.Origin - plane.YAxis * spacing.CurrentValue * i;
                var b = a + plane.XAxis * len;
                doc.Objects.AddLine(a, b);
                if (labels.CurrentValue)
                    doc.Objects.AddTextDot(string.Format("{0:0.##} мм", len * mm), (a + b) / 2);
                RhinoApp.WriteLine("Кривая {0}: {1:0.###} мм", i + 1, len * mm);
            }
            if (go.ObjectCount > 1)
                RhinoApp.WriteLine("Общая длина: {0:0.###} мм", total * mm);
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    // Rotate objects in 90° steps around their center to lay a model out for drawings / dimensions
    [Guid("bb71eb58-484f-47e7-930e-080bcfe8f6b6")]
    public class GP_FlipRotate : GoldCommand
    {
        public override string EnglishName { get { return "GP_FlipRotate"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var go = new GetObject();
            go.SetCommandPrompt("Выберите объекты для поворота");
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.GetMultiple(1, 0);
            if (go.CommandResult() != Result.Success) return go.CommandResult();

            var ids = new Guid[go.ObjectCount];
            for (int i = 0; i < ids.Length; i++) ids[i] = go.Object(i).ObjectId;
            doc.Objects.UnselectAll();

            var cplane = Util.ActiveCPlane(doc);
            // 0..2 rotate 90° around CPlane X/Y/Z, 3 flip, 4 stand on the CPlane, 5 move to the CPlane center
            Action<int> apply = idx =>
            {
                var box = Util.WorldBox(doc, ids);
                if (!box.IsValid) return;
                var c = box.Center;
                Transform xf = Transform.Identity;
                if (idx == 0) xf = Transform.Rotation(Math.PI / 2, cplane.XAxis, c);
                else if (idx == 1) xf = Transform.Rotation(Math.PI / 2, cplane.YAxis, c);
                else if (idx == 2) xf = Transform.Rotation(Math.PI / 2, cplane.ZAxis, c);
                else if (idx == 3) xf = Transform.Rotation(Math.PI, cplane.YAxis, c);
                else
                {
                    // Box in CPlane coordinates
                    var toLocal = Transform.PlaneToPlane(cplane, Plane.WorldXY);
                    var local = BoundingBox.Empty;
                    foreach (var id in ids)
                    {
                        var obj = doc.Objects.FindId(id);
                        if (obj != null) local.Union(obj.Geometry.GetBoundingBox(toLocal));
                    }
                    var lc = local.Center;
                    Vector3d move = idx == 4
                        ? -cplane.ZAxis * local.Min.Z
                        : -(cplane.XAxis * lc.X + cplane.YAxis * lc.Y);
                    xf = Transform.Translation(move);
                }
                foreach (var id in ids) doc.Objects.Transform(id, xf, true);
                doc.Views.Redraw();
            };

            if (mode == RunMode.Interactive)
            {
                // Window of big buttons; every press turns the model right away
                var w = new GoldWindow("поворот модели", "Повернуть модель");
                w.Section("Поворот на 90° вокруг осей");
                w.Button("↻  Вокруг X", () => apply(0));
                w.Button("↻  Вокруг Y", () => apply(1));
                w.Button("↻  Вокруг Z", () => apply(2));
                w.Section("Положение");
                w.Button("⇅  Перевернуть", () => apply(3));
                w.Button("⤓  Поставить на CPlane", () => apply(4));
                w.Button("⊕  В центр CPlane", () => apply(5));
                w.OnInfo(() => string.Format("Объектов: {0}. Каждая кнопка поворачивает сразу.", ids.Length));
                // Each button press is its own undo step
                return w.RunLive(doc, () => Result.Success, "ГОТОВО", null);
            }

            while (true)
            {
                var gopt = new GetOption();
                gopt.SetCommandPrompt("Поворот на 90° вокруг оси CPlane (Enter = готово)");
                gopt.AcceptNothing(true);
                int optX = gopt.AddOption("RotX");
                int optY = gopt.AddOption("RotY");
                int optZ = gopt.AddOption("RotZ");
                int optFlip = gopt.AddOption("Flip");
                int optGround = gopt.AddOption("Ground");
                int optCenter = gopt.AddOption("Center");
                var r = gopt.Get();
                if (r != GetResult.Option) break;
                int idx = gopt.Option().Index;
                apply(idx == optX ? 0 : idx == optY ? 1 : idx == optZ ? 2 : idx == optFlip ? 3 : idx == optGround ? 4 : 5);
            }
            return Result.Success;
        }
    }
}
