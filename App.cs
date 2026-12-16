using Autodesk.Revit.UI;
using System;
using System.Reflection;
using System.Windows.Media.Imaging;
using System.IO;
//using System.Windows.Resources;
//using System.Windows.Shapes;


namespace Brand_25
{
    public class App : IExternalApplication
    {
        // Exposed so Text_HideTemp / Text_UnhideTemp can flip which icon
        // is shown on the split button after they run.
        public static SplitButton TextSplitButton { get; private set; }
        public static PushButton HideMarkupsButton { get; private set; }
        public static PushButton UnhideMarkupsButton { get; private set; }

        public Result OnShutdown(UIControlledApplication application)
        {
            return Result.Succeeded;
        }

        public Result OnStartup(UIControlledApplication application)
        {
            //string assembName = Assembly.GetExecutingAssembly().Location;
            //string path = System.IO.Path.GetDirectoryName(assembName);

            string tabName = "Brand";
            application.CreateRibbonTab(tabName);


            RibbonPanel panel1 = application.CreateRibbonPanel(tabName, "Grid");
            PushButtonData btnData1a = new PushButtonData("btn1a", "Propagate\nGrid Status", Assembly.GetExecutingAssembly().Location, "Brand_25.Grid_PropagateStatus");
            PushButtonData btnData1b = new PushButtonData("btn1b", "Togggle Grid\nBubbles", Assembly.GetExecutingAssembly().Location, "Brand_25.Grid_BubbleToggle");
            PushButtonData btnData1c = new PushButtonData("btn1c", "Trim/Extend\nGrids", Assembly.GetExecutingAssembly().Location, "Brand_25.Grid_TrimGrid");
            btnData1a.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Grid_Propagate_Status_32.png");
            btnData1b.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Grid_Toggle_Bubble_32.png");
            btnData1c.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Grid_Trim_Extend_32.png");
            btnData1a.ToolTip = "Copy the status of the grids (gridline visibility, gridline extent and bubble visibility) from active view to views selected.\nNote: There is a built-in function in Revit called 'Propagate Extents' in the contextual menu of grids";
            btnData1b.ToolTip = "Box-select grid ends to toggle their bubbles. Right-click > Cancel or Esc to finish.";
            btnData1c.ToolTip = "Trim or Extend grid lines to a detail line created by user.";
            panel1.AddItem(btnData1a);
            panel1.AddItem(btnData1b);
            panel1.AddItem(btnData1c);


            RibbonPanel panel2 = application.CreateRibbonPanel(tabName, "Curtain Wall");
            PushButtonData btnData2a = new PushButtonData("btn2a", "Disallow Join\nCurtain Walls", Assembly.GetExecutingAssembly().Location, "Brand_25.CW_DisallowJoin");
            btnData2a.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Wall_Joint_Disallow_32.png");
            btnData2a.ToolTip = "Change the wall end conditions of selected Curtain Wall types to 'Disallow Join'";
            panel2.AddItem(btnData2a);


            RibbonPanel panel3 = application.CreateRibbonPanel(tabName, "Room");
            PushButtonData btnData3a = new PushButtonData("btn3a", "Re-center\nRoom Point", Assembly.GetExecutingAssembly().Location, "Brand_25.Room_Recentre");
            PushButtonData btnData3b1 = new PushButtonData("btn3b1", "Create\nInternal Elev", Assembly.GetExecutingAssembly().Location, "Brand_25.Room_CreateIntElev");
            PushButtonData btnData3b2 = new PushButtonData("btn3b2", "Rename\nInternal Elev", Assembly.GetExecutingAssembly().Location, "Brand_25.Elev_RenameFromRoom");
            PushButtonData btnData3c = new PushButtonData("btn3c", "Int Elev\non Sheet", Assembly.GetExecutingAssembly().Location, "Brand_25.Elev_PlaceOnSheets");
            PushButtonData btnData3d = new PushButtonData("btn3d", "Elevation\nView Outline", Assembly.GetExecutingAssembly().Location, "Brand_25.Elev_SetOutlineLineWeight");
            btnData3a.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Room_Re-center_32.png");
            btnData3b1.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.intelev_32.png");
            btnData3b2.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png"); // swap for a real icon
            btnData3c.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.elev_on_sheet_32.png"); 
            btnData3d.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png"); // swap for a real icon
            btnData3a.ToolTip = "Relocate the Room insertion point to the centre of the room";
            btnData3b1.ToolTip = "Create internal elevations for selected rooms";
            btnData3b2.ToolTip = "Rename internal elevations to align with current room data";
            btnData3c.ToolTip = "Place internal elevation views onto a sheet in a row-packed layout, creating additional sheets as needed.";
            btnData3d.ToolTip = "Adjust Line Weight of the Crop Box of a particular Elevation Type";
            
            panel3.AddItem(btnData3a);
            //panel3.AddItem(btnData3b);
            
            SplitButtonData sbData2 = new SplitButtonData("splitButton2", "split");
            SplitButton sb2 = panel3.AddItem(sbData2) as SplitButton;
            PushButton cIE = sb2.AddPushButton(btnData3b1);
            PushButton rIE = sb2.AddPushButton(btnData3b2);

            panel3.AddItem(btnData3c);
            panel3.AddItem(btnData3d);


            RibbonPanel panel4 = application.CreateRibbonPanel(tabName, "Text");
            PushButtonData btnData4a = new PushButtonData("btn4a", "Hide\nMark-ups", Assembly.GetExecutingAssembly().Location, "Brand_25.Text_HideTemp");
            PushButtonData btnData4b = new PushButtonData("btn4b", "UnHide\nMark-ups", Assembly.GetExecutingAssembly().Location, "Brand_25.Text_UnhideTemp");
            
            btnData4a.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.hide_markup_32.png");
            btnData4b.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.unhide_markup_32.png");
            
            btnData4a.ToolTip = "Hide the Markup and Temp Text by keyword in Text Type";
            btnData4b.ToolTip = "Unhide the hidden text. You must have a hidden text to proceed with.";

            SplitButtonData sbData1 = new SplitButtonData("splitButton1", "split");
            SplitButton sb1 = panel4.AddItem(sbData1) as SplitButton;
            PushButton pbHide = sb1.AddPushButton(btnData4a);
            PushButton pbUnhide = sb1.AddPushButton(btnData4b);


            RibbonPanel panel5 = application.CreateRibbonPanel(tabName, "Windows");
            PushButtonData btnData5a = new PushButtonData("btn5a", "Assign\nWin Mark", Assembly.GetExecutingAssembly().Location, "Brand_25.Win_AssignMark");
            PushButtonData btnData5b = new PushButtonData("btn5b", "Create\nWin Elev", Assembly.GetExecutingAssembly().Location, "Brand_25.Win_CreateElevations");
            PushButtonData btnData5c = new PushButtonData("btn5c", "Dimension\nWin Elev", Assembly.GetExecutingAssembly().Location, "Brand_25.Win_DimensionElevations");
            PushButtonData btnData5d = new PushButtonData("btn5d", "Win Elev\non Sheet", Assembly.GetExecutingAssembly().Location, "Brand_25.Win_PlaceElevOnSheets");
            btnData5a.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Win_Mark_32.png"); // swap for a real icon
            btnData5b.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Win_CreateEle_32.png"); // swap for a real icon
            btnData5c.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Win_Dim_48.png"); // swap for a real icon
            btnData5d.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Win_PlaceOnSheet_64.png");
            btnData5a.ToolTip = "Assigns Mark/BA_Mark to windows and doors based on the room(s) they sit between.";
            btnData5b.ToolTip = "Create Elevations for Aluminium Windows and Doors";
            btnData5c.ToolTip = "Tie Dimensions on Window Elevations";
            btnData5d.ToolTip = "Place window/door elevation views onto a sheet in a row-packed layout, creating additional sheets as needed.";
            PushButtonData btnData5e = new PushButtonData("btn5e", "Tag\nWin/Doors", Assembly.GetExecutingAssembly().Location, "Brand_25.Win_TagAll");
            btnData5e.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Win_Tag_32.png"); // swap for a real icon
            btnData5e.ToolTip = "Tags every curtain wall (BA_TypeFilter = CW) and every door visible in the active view.";
            panel5.AddItem(btnData5e);
            panel5.AddItem(btnData5a);
            panel5.AddItem(btnData5b);
            panel5.AddItem(btnData5c);
            panel5.AddItem(btnData5d);

            RibbonPanel panel6 = application.CreateRibbonPanel(tabName, "Consolidation");
            PushButtonData btnData6a = new PushButtonData("btn6a", "Find Duplicated\nKeynotes", Assembly.GetExecutingAssembly().Location, "Brand_25.Mat_FindDupKeynote");
            btnData6a.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Keynote_Consolidate_64.png"); // swap for a real icon
            btnData6a.ToolTip = "Find all materials that share the same Keynote value and display them in a grouped report.";
            panel6.AddItem(btnData6a);

            PushButtonData btnData6b = new PushButtonData("btn6b", "Consolidate\nLine Styles", Assembly.GetExecutingAssembly().Location, "Brand_25.Line_ConsolidateStyles");
            btnData6b.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Line_Consolidate_64.png");
            btnData6b.ToolTip = "Finds unused line styles, then consolidates duplicate line styles sharing the same weight/colour/pattern.";
            panel6.AddItem(btnData6b);

            PushButtonData btnData6c = new PushButtonData("btn6c", "Consolidate\nText Types", Assembly.GetExecutingAssembly().Location, "Brand_25.Text_ConsolidateTypes");
            btnData6c.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Text_ConsolidateType_32.png");
            btnData6c.ToolTip = "Find TextNote Types with identical attributes and consolidate duplicates into a single type.";
            panel6.AddItem(btnData6c);

            RibbonPanel panel7 = application.CreateRibbonPanel(tabName, "Sheets");
            PushButtonData btnData7a = new PushButtonData("btn7a", "Align Plans\non Sheets", Assembly.GetExecutingAssembly().Location, "Brand_25.Plan_AlignOnSheets");
            btnData7a.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png"); // swap for a real icon
            btnData7a.ToolTip = "Align selected plan viewports on other sheets to the same setting-out as a chosen source plan (via Project Base Point). Views whose rotation differs from the source are skipped and logged.";
            panel7.AddItem(btnData7a);

            //PushButtonData btnDataLineB = new PushButtonData("btnLineB", "Test filled region", Assembly.GetExecutingAssembly().Location, "Brand_25.Test_FilledRegionModifier");
            //btnDataLineB.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png");
            //btnDataLineB.ToolTip = "test";
            //panelTest.AddItem(btnDataLineB);

            RibbonPanel panel8 = application.CreateRibbonPanel(tabName, "Tests");
            PushButtonData btnElementTreeData = new PushButtonData("btnElementTree", "Select Elements\nby Tree", Assembly.GetExecutingAssembly().Location, "Brand_25.Element_SelectByTree");
            btnElementTreeData.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png");
            btnElementTreeData.ToolTip = "Browse every model element as Category > Family > Type > Instance, check any combination, and set it as the current Revit selection.";
            panel8.AddItem(btnElementTreeData);

            RibbonPanel panelLuna = application.CreateRibbonPanel(tabName, "Luna");
            PushButtonData btnDatal1 = new PushButtonData("btnl1", "Create\nFloor Finish", Assembly.GetExecutingAssembly().Location, "Brand_25.Room_CreateFloorFinish");
            btnDatal1.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png"); // swap for a real icon
            btnDatal1.ToolTip = "Create floor finishes from selected rooms (outline at wall finish), bottom aligned to the level plus an optional offset.";
            panelLuna.AddItem(btnDatal1);
            PushButtonData btnDatal2 = new PushButtonData("btnl2", "Mass\nFrom Excel", Assembly.GetExecutingAssembly().Location, "Brand_25.Luna_CreateMassFromExcel");
            btnDatal2.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png"); // swap for a real icon
            btnDatal2.ToolTip = "Create Mass families from Excel Area Schedule.";
            panelLuna.AddItem(btnDatal2);

            RibbonPanel panelMaddy = application.CreateRibbonPanel(tabName, "Maddy");
            PushButtonData btnDatam1 = new PushButtonData("btnm1", "Room From\nMass", Assembly.GetExecutingAssembly().Location, "Brand_25.Room_FromMass");
            btnDatam1.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png"); // swap for a real icon
            btnDatam1.ToolTip = "Create an unplaced Room for every Mass with a BA_Material_AreaGroup value, and copy the briefing parameters across.";
            panelMaddy.AddItem(btnDatam1);



            RibbonPanel panelSimon = application.CreateRibbonPanel(tabName, "Simon");
            PushButtonData btnDataS1 = new PushButtonData("btns1", "Erase\nDemolished", Assembly.GetExecutingAssembly().Location, "Brand_25.Phase_EraseDemolished");
            btnDataS1.LargeImage = LoadEmbeddedImage("Brand_25.Resources.Images.Placeholder_32.png"); // swap for a real icon
            btnDataS1.ToolTip = "Permanently delete the elements demolished in the phase(s) you choose, with a preview before deleting and a log.";
            panelSimon.AddItem(btnDataS1);

            // CurrentButton can only be set while IsSynchronizedWithCurrentItem stays true
            // (Revit throws InvalidOperationException otherwise). Leaving it at its default
            // (true) still lets us override the icon manually after each command runs —
            // our assignment in Text_HideTemp/Text_UnhideTemp happens after Revit's own
            // auto-sync-on-click, so it takes precedence.
            sb1.CurrentButton = pbHide; // nothing hidden yet at startup

            TextSplitButton = sb1;
            HideMarkupsButton = pbHide;
            UnhideMarkupsButton = pbUnhide;

            //btnData6.LargeImage = new BitmapImage(new Uri(path + "\\placeholder_32.png"));
            //btnData2a.Image = new BitmapImage(new Uri(path + "\\placeholder_16.png"));
            //btnData3a.Image = new BitmapImage(new Uri(path + "\\placeholder_16.png"));
            //PushButtonData btnData6 = new PushButtonData("btn6", "Placeholder6", assembName, "Brand_25.ShowDialog");

            //panel1.AddSeparator();
            //panel1.AddStackedItems(btnData2a, btnData3a);


            return Result.Succeeded;
        }
        private BitmapImage LoadEmbeddedImage(string resourceName)
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            using (Stream stream = assembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null) throw new Exception($"Embedded resource not found: {resourceName}");

                BitmapImage image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = stream;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                return image;
            }
        }
    }
}
