using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    // Weight of the selected metal in all common alloys
    [Guid("7a10bb9d-91d7-4c8f-a9bb-11fec3a18bc0")]
    public class GP_MetalWeight : GoldCommand
    {
        public override string EnglishName { get { return "GP_MetalWeight"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var go = new GetObject();
            go.SetCommandPrompt("Выберите металл (замкнутые тела или сетки)");
            go.GeometryFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.InstanceReference;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.GetMultiple(1, 0);
            if (go.CommandResult() != Result.Success) return go.CommandResult();

            double mm = Util.ToMm(doc);
            double total = 0;
            int open = 0;
            for (int i = 0; i < go.ObjectCount; i++)
            {
                double v;
                Point3d c;
                if (Util.TryVolume(Util.WorldGeometry(go.Object(i).Object()), out v, out c)) total += v;
                else open++;
            }
            double vmm3 = total * mm * mm * mm;

            var sb = new StringBuilder();
            sb.AppendLine(string.Format("Объём: {0:0.###} мм³ ({1} объектов)", vmm3, go.ObjectCount - open));
            if (open > 0) sb.AppendLine(string.Format("Пропущено незамкнутых объектов: {0}", open));
            sb.AppendLine();
            for (int i = 0; i < Materials.MetalNames.Length; i++)
                sb.AppendLine(string.Format("{0,-18} {1,8:0.00} г", Materials.MetalNames[i], vmm3 * Materials.MetalDensity[i] / 1000.0));
            sb.AppendLine();
            sb.AppendLine("Плотности средние, точный вес зависит от лигатуры.");

            RhinoApp.WriteLine(sb.ToString());
            if (mode == RunMode.Interactive)
                ReportWindow.Show("вес металла", "Вес металла", sb.ToString().TrimEnd());
            return Result.Success;
        }
    }

    class GemInfo
    {
        public Guid Id;
        public double Volume;   // mm3
        public double Diameter; // mm
    }

    static class Gems
    {
        public static GemInfo Measure(RhinoDoc doc, RhinoObject obj)
        {
            var geoms = Util.WorldGeometry(obj);
            double v;
            Point3d c;
            if (!Util.TryVolume(geoms, out v, out c)) return null;
            double mm = Util.ToMm(doc);
            var info = new GemInfo();
            info.Id = obj.Id;
            info.Volume = v * mm * mm * mm;
            info.Diameter = Util.GemDiameter(geoms, c) * mm;
            return info;
        }

        public static bool SameGem(GemInfo a, GemInfo b)
        {
            return Math.Abs(a.Diameter - b.Diameter) < 0.02 && Math.Abs(a.Volume - b.Volume) <= 0.01 * Math.Max(a.Volume, b.Volume);
        }

        public static List<RhinoObject> ObjectsOnGemLayers(RhinoDoc doc)
        {
            var settings = new ObjectEnumeratorSettings();
            settings.NormalObjects = true;
            settings.LockedObjects = true;
            settings.HiddenObjects = false;
            settings.ObjectTypeFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.InstanceReference;
            return doc.Objects.GetObjectList(settings).Where(o => Util.IsGemLayer(doc, o.Attributes.LayerIndex)).ToList();
        }
    }

    // Count gems by size and estimate carat weight from the real volume
    [Guid("75f0c6e5-aede-420f-8b04-47540830743a")]
    public class GP_GemReport : GoldCommand
    {
        static int s_stone = 0;

        public override string EnglishName { get { return "GP_GemReport"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var go = new GetObject();
            go.GeometryFilter = ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.InstanceReference;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.AcceptNothing(true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);

            var objects = new List<RhinoObject>();
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Выберите камни (Enter = все объекты на слоях Gems)");
                go.AddOptionList("Stone", Materials.StoneNames, s_stone);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option)
                {
                    s_stone = go.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r == GetResult.Nothing) objects = Gems.ObjectsOnGemLayers(doc);
                else if (r == GetResult.Object)
                    for (int i = 0; i < go.ObjectCount; i++) objects.Add(go.Object(i).Object());
                else return go.CommandResult();
                break;
            }
            if (objects.Count == 0)
            {
                RhinoApp.WriteLine("Камни не найдены. Выберите их вручную или положите на слой с \"Gem\" в названии.");
                return Result.Nothing;
            }

            var gems = new List<GemInfo>();
            int skipped = 0;
            foreach (var o in objects)
            {
                var g = Gems.Measure(doc, o);
                if (g != null) gems.Add(g);
                else skipped++;
            }

            // Group identical gems
            var groups = new List<List<GemInfo>>();
            foreach (var g in gems.OrderByDescending(x => x.Diameter))
            {
                var grp = groups.FirstOrDefault(x => Gems.SameGem(x[0], g));
                if (grp == null) groups.Add(new List<GemInfo> { g });
                else grp.Add(g);
            }

            Func<int, string> report = stone =>
            {
                double density = Materials.StoneDensity[stone];
                var sb = new StringBuilder();
                sb.AppendLine(string.Format("Камень: {0} ({1} г/см³)", Materials.StoneNames[stone], density));
                sb.AppendLine();
                sb.AppendLine(string.Format("{0,8} {1,6} {2,10} {3,10}", "Ø≈ мм", "шт.", "ct/шт", "ct всего"));
                double totalCt = 0;
                foreach (var grp in groups)
                {
                    double ct = grp.Average(x => x.Volume) * density / 200.0; // 1 ct = 200 mg, density g/cm3 = mg/mm3
                    totalCt += ct * grp.Count;
                    sb.AppendLine(string.Format("{0,8:0.00} {1,6} {2,10:0.000} {3,10:0.000}", grp[0].Diameter, grp.Count, ct, ct * grp.Count));
                }
                sb.AppendLine();
                sb.AppendLine(string.Format("Всего: {0} шт., {1:0.000} ct ({2:0.000} г)", gems.Count, totalCt, totalCt * 0.2));
                if (skipped > 0) sb.AppendLine(string.Format("Пропущено незамкнутых объектов: {0}", skipped));
                return sb.ToString().TrimEnd();
            };

            RhinoApp.WriteLine(report(s_stone));
            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("отчёт по камням", "Отчёт по камням");
                w.Section("Какой камень");
                var stone = w.Drop("Камень", Materials.StoneNames, s_stone);
                w.Section("Камни по размерам");
                w.MonoInfo = true;
                w.OnInfo(() => report(stone.Index));
                w.OnPreview(() =>
                {
                    var set = new PreviewSet();
                    foreach (var g in gems)
                    {
                        var o = doc.Objects.FindId(g.Id);
                        var m = o != null ? Util.ObjectMesh(o, MeshingParameters.FastRenderMesh) : null;
                        if (m != null) set.Gems.Add(m);
                    }
                    return set;
                });
                return w.RunLive(doc, () => { s_stone = stone.Index; return Result.Success; }, "Закрыть", null);
            }
            return Result.Success;
        }
    }

    // Select every gem with the same size as the picked one
    [Guid("3675108d-69c2-4095-af20-5e5100e1f5ef")]
    public class GP_SelectSameGems : GoldCommand
    {
        public override string EnglishName { get { return "GP_SelectSameGems"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            ObjRef objRef;
            var rc = RhinoGet.GetOneObject("Выберите камень-образец", false,
                ObjectType.Brep | ObjectType.Extrusion | ObjectType.Mesh | ObjectType.SubD | ObjectType.InstanceReference, out objRef);
            if (rc != Result.Success) return rc;
            var sample = Gems.Measure(doc, objRef.Object());
            if (sample == null)
            {
                RhinoApp.WriteLine("Образец не замкнутый, размер не определить.");
                return Result.Failure;
            }

            var candidates = Gems.ObjectsOnGemLayers(doc);
            int layer = objRef.Object().Attributes.LayerIndex;
            var settings = new ObjectEnumeratorSettings();
            settings.LayerIndexFilter = layer;
            settings.NormalObjects = true;
            settings.HiddenObjects = false;
            foreach (var o in doc.Objects.GetObjectList(settings))
                if (!Util.IsGemLayer(doc, layer)) candidates.Add(o);

            int n = 0;
            foreach (var o in candidates)
            {
                var g = Gems.Measure(doc, o);
                if (g != null && Gems.SameGem(sample, g) && o.Select(true) > 0) n++;
            }
            RhinoApp.WriteLine("Выбрано камней Ø≈{0:0.00} мм: {1}", sample.Diameter, n);
            doc.Views.Redraw();
            return Result.Success;
        }
    }

    [Guid("aea10eba-9231-4a87-9246-54ff59ce7992")]
    public class GP_Help : GoldCommand
    {
        public override string EnglishName { get { return "GP_Help"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            const string text =
                "GoldPlus: команды\r\n\r\n" +
                "GP_CurveUnroll      кривые/рёбра -> прямые линии той же длины\r\n" +
                "GP_FlipRotate       поворот на 90° по осям, Flip, на CPlane, в центр\r\n" +
                "GP_BraceletResizer  новый размер браслета/шинки без изменения толщины\r\n" +
                "GP_RingSize         окружность нужного размера кольца (RU/EU/US)\r\n" +
                "GP_RingSizeOf       размер кольца по выбранной кривой\r\n" +
                "GP_MetalWeight      вес металла во всех сплавах\r\n" +
                "GP_GemReport        камни: количество по размерам и караты\r\n" +
                "GP_SelectSameGems   выбрать все камни того же размера\r\n" +
                "GP_SmartCurve       плавная кривая с предпросмотром и Undo\r\n" +
                "GP_SmartCurveOnObject  то же, но по поверхности/сетке/SubD\r\n" +
                "GP_TextObject       объёмный текст на объекте: гравировка или рельеф\r\n" +
                "GP_CoverObject      замкнутая сетка-оболочка (ShrinkWrap), на CPlane, плоское основание\r\n" +
                "GP_ShellObject      каттер облегчения с заданной толщиной стенки\r\n" +
                "GP_SideCathedralRing  шинка с поднятыми плечами (кафедрал) под касту\r\n" +
                "GP_FlowCurveOnObject  перетекание объектов на кривую по нормали объекта\r\n" +
                "GP_RopeBuilder      витой жгут из N прядей по кривой\r\n" +
                "GP_ExportObj        экспорт выбранного в OBJ + MTL (ZBrush, KeyShot, Blender)\r\n" +
                "GP_RingBlank        окружность размера кольца + прямая линия её длины (заготовка)\r\n" +
                "GP_ProngGuides      точки и линии посередине между камнями для крапанов\r\n" +
                "GP_RingEngrave      гравировка надписи вдоль кривой на кольце/браслете\r\n" +
                "GP_GemsOnCurve      камни по кривой: 6 огранок, переход размеров, крапаны\r\n" +
                "GP_ProngBuilder     крапаны вокруг камня любой формы, 3–64 штуки, с окном\r\n" +
                "GP_Edit             изменить готовые крапаны (то же окно), даже после сохранения\r\n" +
                "GP_GemCollision     пересекающиеся и слишком близкие камни\r\n" +
                "GP_ChainBuilder     цепочка из сцепленных звеньев по кривой + вес\r\n" +
                "GP_Milgrain         мильгрейн: ряд шариков по кривым и рёбрам\r\n" +
                "GP_SelectSimilar    выбрать объекты с тем же объёмом/площадью/длиной\r\n" +
                "GP_ExportEachSTL    каждый объект в отдельный STL (в мм)\r\n" +
                "GP_FlowMesh         перенос объектов с сетки на сетку, с History\r\n" +
                "GP_Simulation       физика: падают и висят шарики, цепочки, верёвки\r\n" +
                "GP_DropToSurface    уронить объекты на поверхность/сетку\r\n" +
                "GP_Scatter          раскидать копии по поверхностям\r\n" +
                "GP_RotateEach       повернуть каждый вокруг своего центра\r\n" +
                "GP_ScaleEach        масштабировать каждый от своего центра\r\n" +
                "GP_ThicknessAt      точная толщина стенки в точке\r\n" +
                "GP_ThinSpots        найти все места тоньше минимума\r\n" +
                "GP_ClosestDistance  минимальное расстояние между двумя объектами\r\n";
            RhinoApp.WriteLine(text);
            if (mode == RunMode.Interactive)
                ReportWindow.Show("справка", "Команды GoldPlus", text.Replace("GoldPlus: команды\r\n\r\n", "").TrimEnd(),
                    "Каждая команда есть кнопкой на панели GoldPlus; наведи мышь — появится подсказка.");
            return Result.Success;
        }
    }
}
