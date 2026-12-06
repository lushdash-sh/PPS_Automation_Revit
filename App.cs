using System;
using System.Reflection;
using Autodesk.Revit.UI;

namespace StructAutoDetailing
{
    public class App : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            const string tabName = "PPS Shop Tools";

            try { application.CreateRibbonTab(tabName); } catch { }

            string asm = Assembly.GetExecutingAssembly().Location;

            // ONE button for every element and every view: columns, walls and beams, in elevation, section or plan.
            // The command analyses the part you pick and builds its pop-up from what it finds, so the old
            // "Structural Framing Dimensioning" and "Smart Wall Dimensioning" buttons are no longer needed.
            RibbonPanel panel = application.CreateRibbonPanel(tabName, "Smart Dimensioning");
            AddButton(panel, asm,
                "cmdSmartDim", "Smart\nDimensioning",
                "StructAutoDetailing.ColumnSectionDimensioningCommand",
                "Dimension any precast column, wall or beam in an elevation or section view. Pick the part, tick the dimensions found in it in the pop-up, and they are placed with labels.");

            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application) => Result.Succeeded;

        private static void AddButton(RibbonPanel panel, string assemblyPath,
            string internalName, string text, string className, string tooltip)
        {
            var data = new PushButtonData(internalName, text, assemblyPath, className);
            if (panel.AddItem(data) is PushButton btn)
                btn.ToolTip = tooltip;
        }
    }
}