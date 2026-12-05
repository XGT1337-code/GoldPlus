using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    // Each selected object to its own binary STL (for printing services / casting houses), named by object name or layer
    [Guid("c4aa3add-95d9-4e84-a6ee-c97686e8fbe6")]
    public class GP_ExportEachSTL : GoldCommand
    {
        static int s_quality = 1;
        static bool s_toMm = true;
        static string s_lastPath = "";

        public override string EnglishName { get { return "GP_ExportEachSTL"; } }

        static void WriteStl(string path, Mesh mesh, double scale)
        {
            mesh.Faces.ConvertQuadsToTriangles();
            mesh.FaceNormals.ComputeFaceNormals();
            using (var w = new BinaryWriter(File.Create(path)))
            {
                var header = new byte[80];
                var text = Encoding.ASCII.GetBytes("GoldPlus STL");
                Array.Copy(text, header, text.Length);
                w.Write(header);
                w.Write((uint)mesh.Faces.Count);
                for (int i = 0; i < mesh.Faces.Count; i++)
                {
                    var f = mesh.Faces[i];
                    var n = mesh.FaceNormals[i];
                    w.Write(n.X); w.Write(n.Y); w.Write(n.Z);
                    foreach (int vi in new[] { f.A, f.B, f.C })
                    {
                        var v = mesh.Vertices[vi];
                        w.Write((float)(v.X * scale)); w.Write((float)(v.Y * scale)); w.Write((float)(v.Z * scale));
                    }
                    w.Write((ushort)0);
                }
            }
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            string[] qualities = { "Draft", "Normal", "Smooth" };
            var toMm = new OptionToggle(s_toMm, "No", "Yes");
            var go = new GetObject();
            go.GeometryFilter = Wrap.Filter | ObjectType.Surface;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Объекты: каждый уйдёт в свой STL-файл");
                go.AddOptionList("Quality", qualities, s_quality);
                go.AddOptionToggle("Millimeters", ref toMm);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option)
                {
                    if (go.Option().EnglishName == "Quality") s_quality = go.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }
            s_toMm = toMm.CurrentValue;
            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("экспорт STL", "Каждый объект — в свой STL");
                w.Section("Сетка");
                var q = w.Pills("Качество", new[] { "Черновое", "Обычное", "Гладкое" }, s_quality);
                var fMm = w.Toggle("Сохранять в миллиметрах", s_toMm);
                w.OnInfo(() => string.Format("Объектов: {0}. Имена файлов — по имени объекта или слою, с номером.", go.ObjectCount));
                if (!w.Run(doc, "ВЫБРАТЬ ПАПКУ")) return Result.Cancel;
                s_quality = q.Index;
                s_toMm = fMm.Value;
            }

            string path;
            if (mode == RunMode.Interactive)
            {
                var dlg = new Rhino.UI.SaveFileDialog();
                dlg.Filter = "STL (*.stl)|*.stl";
                dlg.DefaultExt = "stl";
                dlg.Title = "Папка и начало имени файлов";
                dlg.FileName = !string.IsNullOrEmpty(s_lastPath) ? s_lastPath
                    : (string.IsNullOrEmpty(doc.Name) ? "part" : Path.GetFileNameWithoutExtension(doc.Name)) + ".stl";
                if (!dlg.ShowSaveDialog()) return Result.Cancel;
                path = dlg.FileName;
            }
            else
            {
                var rc = RhinoGet.GetString("Путь и начало имени .stl", false, ref s_lastPath);
                if (rc != Result.Success) return rc;
                path = s_lastPath;
            }
            s_lastPath = path;
            string dir = Path.GetDirectoryName(path);
            string prefix = Path.GetFileNameWithoutExtension(path);

            var mp = GP_ExportObj.Meshing(s_quality);
            double scale = s_toMm ? Util.ToMm(doc) : 1.0;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int written = 0;
            for (int i = 0; i < go.ObjectCount; i++)
            {
                var o = go.Object(i).Object();
                var mesh = Util.ObjectMesh(o, mp);
                if (mesh == null) continue;
                var layer = doc.Layers.FindIndex(o.Attributes.LayerIndex);
                string label = GP_ExportObj.Clean(!string.IsNullOrEmpty(o.Attributes.Name) ? o.Attributes.Name : (layer != null ? layer.Name : "part"));
                string name = string.Format("{0}_{1}_{2:00}", prefix, label, i + 1);
                while (!used.Add(name)) name += "_";
                try
                {
                    WriteStl(Path.Combine(dir, name + ".stl"), mesh, scale);
                    written++;
                }
                catch (Exception ex)
                {
                    RhinoApp.WriteLine("Не удалось записать {0}: {1}", name, ex.Message);
                }
            }
            RhinoApp.WriteLine("Записано STL-файлов: {0} в {1}{2}", written, dir, s_toMm ? " (в миллиметрах)" : "");
            return written > 0 ? Result.Success : Result.Failure;
        }
    }

    // Export the selection as OBJ (+MTL with layer/object colors) for ZBrush, KeyShot, Blender, printing services
    [Guid("951a0c9d-b2cd-4a65-882f-c5202d98bf87")]
    public class GP_ExportObj : GoldCommand
    {
        static int s_quality = 1;
        static int s_groups = 0;
        static bool s_yUp = false;
        static bool s_materials = true;
        static string s_lastPath = "";

        public override string EnglishName { get { return "GP_ExportObj"; } }

        internal static MeshingParameters Meshing(int quality)
        {
            switch (quality)
            {
                case 0: return MeshingParameters.FastRenderMesh;
                case 2: return new MeshingParameters(0.8);
                default: return MeshingParameters.QualityRenderMesh;
            }
        }

        internal static string Clean(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '-' ? c : '_');
            return sb.Length > 0 ? sb.ToString() : "object";
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            string[] qualities = { "Draft", "Normal", "Smooth" };
            string[] groupings = { "ByObject", "ByLayer" };
            var yUp = new OptionToggle(s_yUp, "No", "Yes");
            var materials = new OptionToggle(s_materials, "No", "Yes");

            var go = new GetObject();
            go.GeometryFilter = Wrap.Filter | ObjectType.Surface;
            go.GroupSelect = true;
            go.EnablePreSelect(true, true);
            go.DeselectAllBeforePostSelect = false;
            go.EnableClearObjectsOnEntry(false);
            go.EnableUnselectObjectsOnExit(false);
            while (true)
            {
                go.ClearCommandOptions();
                go.SetCommandPrompt("Выберите объекты для экспорта в OBJ");
                go.AddOptionList("Quality", qualities, s_quality);
                go.AddOptionList("Groups", groupings, s_groups);
                go.AddOptionToggle("YUp", ref yUp);
                go.AddOptionToggle("Materials", ref materials);
                var r = go.GetMultiple(1, 0);
                if (r == GetResult.Option)
                {
                    if (go.Option().EnglishName == "Quality") s_quality = go.Option().CurrentListOptionIndex;
                    if (go.Option().EnglishName == "Groups") s_groups = go.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r != GetResult.Object) return go.CommandResult();
                break;
            }
            s_yUp = yUp.CurrentValue;
            s_materials = materials.CurrentValue;
            if (mode == RunMode.Interactive)
            {
                var w = new GoldWindow("экспорт OBJ", "Экспорт в OBJ");
                w.Section("Сетка");
                var q = w.Pills("Качество", new[] { "Черновое", "Обычное", "Гладкое" }, s_quality);
                var grp = w.Pills("Группы", new[] { "По объектам", "По слоям" }, s_groups);
                w.Section("Для программы");
                var fY = w.Toggle("Ось Y вверх (ZBrush, Blender, KeyShot)", s_yUp);
                var fM = w.Toggle("Цвета слоёв в материалы (.mtl)", s_materials);
                w.OnInfo(() => string.Format("Объектов: {0}.", go.ObjectCount));
                if (!w.Run(doc, "СОХРАНИТЬ")) return Result.Cancel;
                s_quality = q.Index;
                s_groups = grp.Index;
                s_yUp = fY.Value;
                s_materials = fM.Value;
            }

            string path;
            if (mode == RunMode.Interactive)
            {
                var dlg = new Rhino.UI.SaveFileDialog();
                dlg.Filter = "OBJ (*.obj)|*.obj";
                dlg.DefaultExt = "obj";
                dlg.FileName = !string.IsNullOrEmpty(s_lastPath) ? s_lastPath
                    : (string.IsNullOrEmpty(doc.Name) ? "export" : Path.GetFileNameWithoutExtension(doc.Name)) + ".obj";
                if (!dlg.ShowSaveDialog()) return Result.Cancel;
                path = dlg.FileName;
            }
            else
            {
                var rc = RhinoGet.GetString("Путь к файлу .obj", false, ref s_lastPath);
                if (rc != Result.Success) return rc;
                path = s_lastPath;
            }
            if (!path.EndsWith(".obj", StringComparison.OrdinalIgnoreCase)) path += ".obj";
            s_lastPath = path;

            var mp = Meshing(s_quality);
            var inv = CultureInfo.InvariantCulture;
            var obj = new StringBuilder();
            var mtl = new StringBuilder();
            var usedMaterials = new HashSet<string>();
            string mtlName = Path.GetFileNameWithoutExtension(path) + ".mtl";
            obj.AppendLine("# GoldPlus OBJ export, units: " + doc.ModelUnitSystem);
            if (s_materials) obj.AppendLine("mtllib " + mtlName);

            int vBase = 1, written = 0, faces = 0;
            var items = new List<RhinoObject>();
            for (int i = 0; i < go.ObjectCount; i++) items.Add(go.Object(i).Object());
            if (s_groups == 1) items = items.OrderBy(o => o.Attributes.LayerIndex).ToList();
            int lastLayer = -1;

            foreach (var o in items)
            {
                var mesh = new Mesh();
                foreach (var g in Util.WorldGeometry(o))
                {
                    var m = Util.ToMesh(g, mp);
                    if (m != null) mesh.Append(m);
                }
                if (mesh.Vertices.Count == 0) continue;
                mesh.Normals.ComputeNormals();
                mesh.Compact();

                var layer = doc.Layers.FindIndex(o.Attributes.LayerIndex);
                string layerName = Clean(layer != null ? layer.Name : "Default");
                if (s_groups == 0)
                    obj.AppendLine("o " + Clean(string.IsNullOrEmpty(o.Attributes.Name) ? layerName + "_" + written : o.Attributes.Name));
                else if (o.Attributes.LayerIndex != lastLayer)
                    obj.AppendLine("g " + layerName);
                lastLayer = o.Attributes.LayerIndex;

                if (s_materials)
                {
                    var color = o.Attributes.DrawColor(doc);
                    string matName = s_groups == 1 ? layerName : string.Format("{0}_{1:X2}{2:X2}{3:X2}", layerName, color.R, color.G, color.B);
                    if (usedMaterials.Add(matName))
                    {
                        mtl.AppendLine("newmtl " + matName);
                        mtl.AppendLine(string.Format(inv, "Kd {0:0.###} {1:0.###} {2:0.###}", color.R / 255.0, color.G / 255.0, color.B / 255.0));
                        mtl.AppendLine("Ka 0 0 0");
                        mtl.AppendLine("Ks 0.5 0.5 0.5");
                        mtl.AppendLine("Ns 100");
                        mtl.AppendLine();
                    }
                    obj.AppendLine("usemtl " + matName);
                }

                foreach (Point3f v in mesh.Vertices)
                {
                    if (s_yUp) obj.AppendLine(string.Format(inv, "v {0:0.######} {1:0.######} {2:0.######}", v.X, v.Z, -v.Y));
                    else obj.AppendLine(string.Format(inv, "v {0:0.######} {1:0.######} {2:0.######}", v.X, v.Y, v.Z));
                }
                foreach (Vector3f n in mesh.Normals)
                {
                    if (s_yUp) obj.AppendLine(string.Format(inv, "vn {0:0.####} {1:0.####} {2:0.####}", n.X, n.Z, -n.Y));
                    else obj.AppendLine(string.Format(inv, "vn {0:0.####} {1:0.####} {2:0.####}", n.X, n.Y, n.Z));
                }
                foreach (MeshFace f in mesh.Faces)
                {
                    int a = f.A + vBase, b = f.B + vBase, c = f.C + vBase;
                    if (f.IsQuad)
                        obj.AppendLine(string.Format("f {0}//{0} {1}//{1} {2}//{2} {3}//{3}", a, b, c, f.D + vBase));
                    else
                        obj.AppendLine(string.Format("f {0}//{0} {1}//{1} {2}//{2}", a, b, c));
                }
                vBase += mesh.Vertices.Count;
                faces += mesh.Faces.Count;
                written++;
            }

            if (written == 0)
            {
                RhinoApp.WriteLine("Нечего экспортировать: из выбранного не получилось сеток.");
                return Result.Nothing;
            }
            try
            {
                File.WriteAllText(path, obj.ToString(), new UTF8Encoding(false));
                if (s_materials) File.WriteAllText(Path.Combine(Path.GetDirectoryName(path), mtlName), mtl.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine("Не удалось записать файл: {0}", ex.Message);
                return Result.Failure;
            }
            RhinoApp.WriteLine("Экспортировано: {0} объектов, {1} граней -> {2}", written, faces, path);
            return Result.Success;
        }
    }
}
