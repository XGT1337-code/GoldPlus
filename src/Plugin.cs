using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.ApplicationSettings;
using Rhino.Commands;
using Rhino.PlugIns;

[assembly: AssemblyTitle("GoldPlus")]
[assembly: AssemblyDescription("Дополнительные ювелирные команды для Rhino 8 (работают рядом с Grasshopper Gold)")]
[assembly: AssemblyVersion("0.2.0.0")]
[assembly: AssemblyFileVersion("0.2.0.0")]
[assembly: Guid("fa0c775c-143f-406e-be60-3763d93a96f8")]
[assembly: PlugInDescription(DescriptionType.Organization, "GoldPlus")]

namespace GoldPlus
{
    public class GoldPlusPlugin : PlugIn
    {
        public GoldPlusPlugin()
        {
            Instance = this;
        }

        public static GoldPlusPlugin Instance { get; private set; }

        // Load with Rhino so GoldPlus.rui (the toolbar next to the .rhp) opens right away
        public override PlugInLoadTime LoadTime { get { return PlugInLoadTime.AtStartup; } }

        const string HelpMacro = "'_GP_HelpPage";

        protected override LoadReturnCode OnLoad(ref string errorMessage)
        {
            // Rhino's F1 ('_Help) never asks plugin commands for their page, so GoldPlus help gets its own key:
            // Ctrl+Shift+F1 (free by default; a key the user already set is left alone). F1 stays Rhino's help.
            // Earlier builds took over F1 itself; give it back.
            if (ShortcutKeySettings.GetMacro(ShortcutKey.F1) == HelpMacro) ShortcutKeySettings.SetMacro(ShortcutKey.F1, "'_Help");
            if (string.IsNullOrEmpty(ShortcutKeySettings.GetMacro(ShortcutKey.ShiftCtrlF1))) ShortcutKeySettings.SetMacro(ShortcutKey.ShiftCtrlF1, HelpMacro);

            // Splash once the Rhino window is up
            if (Splash.Wanted())
            {
                EventHandler show = null;
                show = (s, e) => { RhinoApp.Idle -= show; Splash.ShowOnce(); };
                RhinoApp.Idle += show;
            }
            return LoadReturnCode.Success;
        }
    }

    // Base for all GoldPlus commands: knows its help page help\<command>.html (page with the demo video)
    public abstract class GoldCommand : Command
    {
        // Full path of the command's help page, or of the index if the command has none; null if help is missing
        public static string HelpPage(string commandName)
        {
            var dir = Path.Combine(Path.GetDirectoryName(typeof(GoldCommand).Assembly.Location), "help");
            var page = Path.Combine(dir, commandName + ".html");
            if (!File.Exists(page)) page = Path.Combine(dir, "index.html");
            return File.Exists(page) ? page : null;
        }

        protected override string CommandContextHelpUrl
        {
            get
            {
                var page = HelpPage(EnglishName);
                return page != null ? new Uri(page).AbsoluteUri : string.Empty;
            }
        }
    }

    // Ctrl+Shift+F1: page of the running GoldPlus command in the browser; the list of all commands otherwise
    [Guid("5b0c8f3e-7d21-4a8e-9a61-2f4c3e9b7d15")]
    [CommandStyle(Style.Transparent)]
    public class GP_HelpPage : Command
    {
        public override string EnglishName { get { return "GP_HelpPage"; } }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            var stack = GetCommandStack() ?? new Guid[0];
            foreach (var id in stack) Debug("stack: " + LookupCommandName(id, true));
            string page = null;
            for (int i = stack.Length - 1; i >= 0 && page == null; i--)
            {
                if (stack[i] == Id) continue;
                var name = LookupCommandName(stack[i], true);
                if (name != null && name.StartsWith("GP_")) page = GoldCommand.HelpPage(name);
            }
            if (page == null) page = GoldCommand.HelpPage("index");
            if (page == null)
            {
                RhinoApp.WriteLine("Справка GoldPlus не найдена: рядом с GoldPlus.rhp нет папки help.");
                return Result.Failure;
            }
            Debug("open: " + page);
            // Shell-opening inside a running command can hang Rhino; explorer.exe opens it in the default browser
            var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + page + "\"");
            psi.UseShellExecute = false;
            System.Diagnostics.Process.Start(psi);
            Debug("opened");
            return Result.Success;
        }

        // GP_DEBUG set: trace to %TEMP%\goldplus_help.log
        static void Debug(string text)
        {
            if (Environment.GetEnvironmentVariable("GP_DEBUG") == null) return;
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "goldplus_help.log"), DateTime.Now.ToString("HH:mm:ss ") + text + "\r\n");
        }
    }
}
