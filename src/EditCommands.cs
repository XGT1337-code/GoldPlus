using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Input;
using Rhino.Input.Custom;

namespace GoldPlus
{
    // Reopen the settings of something GoldPlus built (now: prongs from GP_ProngBuilder) and rebuild it.
    // Works any time later — the settings and the stone link are stored on the objects in the .3dm.
    [Guid("6d44a0f5-5db9-40f9-81aa-a1244de5eb0d")]
    public class GP_Edit : GoldCommand
    {
        public override string EnglishName { get { return "GP_Edit"; } }

        static string Key(RhinoObject o, string key)
        {
            return o.Attributes.GetUserString(key);
        }

        // All objects of one built set (e.g. every prong of one stone)
        static List<RhinoObject> SetMembers(RhinoDoc doc, string setId)
        {
            var settings = new ObjectEnumeratorSettings();
            settings.HiddenObjects = true;
            settings.LockedObjects = true;
            return doc.Objects.GetObjectList(settings).Where(o => Key(o, GP_ProngBuilder.KeySet) == setId).ToList();
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var go = new GetObject();
            go.SetCommandPrompt("Выберите крапаны (или другой объект GoldPlus) для изменения");
            go.EnablePreSelect(true, true);
            go.GroupSelect = true;
            go.SetCustomGeometryFilter((obj, geom, ci) => !string.IsNullOrEmpty(Key(obj, GP_ProngBuilder.KeyCommand)));
            go.GetMultiple(1, 0);
            if (go.CommandResult() != Result.Success) return go.CommandResult();

            // Sets of prongs (with their stones) and sets of gems on curves
            var setIds = new List<string>();
            var gemSets = new List<string>();
            for (int i = 0; i < go.ObjectCount; i++)
            {
                var o = go.Object(i).Object();
                var cmd = Key(o, GP_ProngBuilder.KeyCommand);
                var set = Key(o, GP_ProngBuilder.KeySet);
                if (string.IsNullOrEmpty(set)) continue;
                if (cmd == "GP_ProngBuilder" && !setIds.Contains(set)) setIds.Add(set);
                else if (cmd == "GP_GemsOnCurve" && !gemSets.Contains(set)) gemSets.Add(set);
                else if (cmd != "GP_ProngBuilder" && cmd != "GP_GemsOnCurve") RhinoApp.WriteLine("Этот объект пока нельзя изменить через GP_Edit.");
            }
            doc.Objects.UnselectAll();
            foreach (var set in gemSets)
            {
                var members = SetMembers(doc, set);
                if (members.Count > 0) GP_GemsOnCurve.EditSet(doc, mode, members);
            }
            doc.Views.Redraw();
            if (setIds.Count == 0) return gemSets.Count > 0 ? Result.Success : Result.Nothing;

            var oldIds = new List<Guid>();
            var stones = new List<StoneOutline>();
            ProngSettings st = null;
            int lost = 0;
            foreach (var set in setIds)
            {
                var members = SetMembers(doc, set);
                if (members.Count == 0) continue;
                Guid stoneId;
                var stone = Guid.TryParse(Key(members[0], GP_ProngBuilder.KeyStone), out stoneId) ? doc.Objects.FindId(stoneId) : null;
                var outline = stone != null ? ProngBuilder.Outline(doc, stone) : null;
                if (outline == null)
                {
                    lost++;
                    continue;
                }
                if (st == null) st = ProngSettings.Parse(Key(members[0], GP_ProngBuilder.KeyParams));
                stones.Add(outline);
                oldIds.AddRange(members.Select(m => m.Id));
            }
            if (lost > 0) RhinoApp.WriteLine("Камень не найден для {0} групп крапанов (удалён?) — их не трогаю.", lost);
            if (stones.Count == 0) return Result.Failure;
            doc.Objects.UnselectAll();

            if (mode == RunMode.Interactive)
            {
                // Old prongs are hidden while the window shows the new ones
                foreach (var id in oldIds) doc.Objects.Hide(id, true);
                bool ok;
                try
                {
                    ok = GP_ProngBuilder.ShowDialog(doc, stones, 0, ref st);
                }
                finally
                {
                    foreach (var id in oldIds) doc.Objects.Show(id, true);
                    doc.Views.Redraw();
                }
                if (!ok) return Result.Cancel;
            }
            else if (!AskOptions(ref st)) return Result.Cancel;

            foreach (var id in oldIds) doc.Objects.Delete(id, true);
            int count = GP_ProngBuilder.Commit(doc, stones, st, true);
            RhinoApp.WriteLine("Крапаны перестроены: {0} шт. на {1} камн.", count, stones.Count);
            doc.Views.Redraw();
            return Result.Success;
        }

        // Command-line version for macros: -GP_Edit Count 8 Diameter 0.9 Enter
        static bool AskOptions(ref ProngSettings st)
        {
            string[] tips = { "Round", "Claw", "Flat" };
            var count = new OptionInteger(st.Count, 3, 64);
            var dia = new OptionDouble(st.Dia, 0.1, 5.0);
            var height = new OptionDouble(st.Height, 0, 10);
            var depth = new OptionDouble(st.Depth, 0, 20);
            var grip = new OptionDouble(st.Grip, -2, 2);
            var lean = new OptionDouble(st.Lean, -30, 45);
            var phase = new OptionDouble(st.Phase, 0, 1);
            var byAngle = new OptionToggle(st.ByAngle, "No", "Yes");
            int tip = st.Tip;
            while (true)
            {
                var gopt = new GetOption();
                gopt.SetCommandPrompt("Настройки крапанов (Enter — применить)");
                gopt.AcceptNothing(true);
                gopt.AddOptionInteger("Count", ref count);
                gopt.AddOptionDouble("Diameter", ref dia);
                gopt.AddOptionDouble("Height", ref height);
                gopt.AddOptionDouble("Depth", ref depth);
                gopt.AddOptionDouble("Grip", ref grip);
                gopt.AddOptionDouble("Lean", ref lean);
                gopt.AddOptionDouble("Phase", ref phase);
                gopt.AddOptionList("Tip", tips, tip);
                gopt.AddOptionToggle("ByAngle", ref byAngle);
                var r = gopt.Get();
                if (r == GetResult.Option)
                {
                    if (gopt.Option().EnglishName == "Tip") tip = gopt.Option().CurrentListOptionIndex;
                    continue;
                }
                if (r != GetResult.Nothing) return false;
                break;
            }
            st = new ProngSettings
            {
                Count = count.CurrentValue,
                Dia = dia.CurrentValue,
                Height = height.CurrentValue,
                Depth = depth.CurrentValue,
                Grip = grip.CurrentValue,
                Lean = lean.CurrentValue,
                Phase = phase.CurrentValue,
                Tip = tip,
                ByAngle = byAngle.CurrentValue,
            };
            return true;
        }
    }
}
