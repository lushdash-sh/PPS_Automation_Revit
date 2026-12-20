using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using SD = System.Drawing;
using WF = System.Windows.Forms;

namespace StructAutoDetailing
{
    /// <summary>
    /// Smart Dimensioning for ANY precast part (column, wall, beam) assembly view: elevations (back / front / right / left),
    /// sections and plans.
    ///
    /// Workflow
    ///   1. Click the button and pick the column / assembly in the active view.
    ///   2. The part is ANALYSED: the column body, projecting corbels / blocks, every embed family type and every
    ///      rebar type (end-on bars) found in the selection.
    ///   3. The pop-up is BUILT FROM WHAT WAS FOUND - only real findings are offered. Tick the dimensions you want,
    ///      edit the labels, reorder the rows (the order is the stacking order, nearest the column first).
    ///   4. The dimensions are placed with labels. Anything Revit rejects is reported together with the reason.
    ///
    /// Nothing is tied to one model: embeds are grouped by family type (and can be treated as sleeves, lifting hooks
    /// or plain embeds from the pop-up), rebar is grouped by bar type and by where it sits (corbels / blocks / body),
    /// so there is no "H25" or "CMS" name to type or to get right.
    ///
    /// Centres are dimensioned to the element's OWN centre plane (hooks, sleeves, couplers ...) whenever Revit gives
    /// one that really sits at the centre. Only where there is no such plane (rebar, tubes whose origin is off-centre)
    /// a small marker line is drawn at the exact centre, and every marker line is hidden in the view afterwards.
    /// Only bars that stick out of the part (dowel bars) are offered; inner bars are not.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class ColumnSectionDimensioningCommand : IExternalCommand
    {
        // =====================================================================
        //  SETTINGS
        // =====================================================================

        // Spacing is PAPER millimetres (multiplied by the view scale), nearest row/tier first.
        private const double RowFirstMm = 12.0;     // outermost part of the section -> first row / tier
        private const double RowStepMm = 9.0;       // spacing between rows / tiers
        private const double LabelGapMm = 2.0;      // gap between the end of a row and its label
        private const double MarkerHalfLengthMm = 1.5; // half length of the centre marker lines (paper mm)

        // ---- references: only real centre planes / faces, never random planes
        private const bool UseNativeCentres = true;     // dimension to the family's own centre plane when it sits at the centre
        private const double NativeCentreTolMm = 3.0;
        private const double HookNativeTolMm = 120.0;   // a hook's own centre plane may differ this much from the middle of its drawn symbol   // ... "sits at the centre" = within this distance of the measured centre
        private static readonly bool WhiteOutMarkers = true; // only when '<Invisible lines>' is refused: draw the markers in the background colour (NEVER hide them - Revit drops dimensions to hidden elements)
        private const bool ListInnerRebar = false;      // false = only bars that stick out of the part (dowel bars) are offered
        private const double ProjectTolFt = 0.03;       // a bar must stick out by more than ~9 mm to count as a dowel bar

        // ---- more embed types. Names only suggest a default; the pop-up can change the label and what is measured.
        private const string PicNamePattern = @"(^|[^a-z0-9])pic([^a-z]|$)";            // "STRAIGHT SLEEVE 70 2 PIC"
        private const string CouplerNamePattern = @"grout|coupler|splice";               // groutec couplers
        private const string NotchNamePattern = @"notch|rebate";
        private const string RecessNamePattern = @"recess|pocket|block[\s_-]?out|cut[\s_-]?out|\bopening\b|\bvoid\b";
        private const string LedgeNamePattern = @"ledge|\bnib\b";
        private const string CorbelNamePattern = @"corbel";   // "M_Rectangular Corbel", "M_Sloped Corbel": part of the assembly outline
        private const double CouplerSearchPadFt = 0.5;        // couplers (Bartec Groutec ...) are looked for ~150 mm around the body (other embeds: 30 mm)

        // ---- circle-looking items (couplers, tubes, dowel stubs seen end-on) that no family or bar group covers
        private static readonly bool CircleFallback = true;       // put a marker on the exact centre of every circle the groups do not cover
        private const double CircleMinRadiusMm = 4.0;             // smaller circles are not bars / couplers / tubes
        private const double CircleMaxRadiusMm = 150.0;           // bigger circles are the part itself
        private const double CircleSameCentreFt = 3.0 / 304.8;    // circles whose centres are closer than ~3 mm are one position (a coupler and its bore)
        private const double CircleCoveredFt = 1.5 / 304.8;       // a circle this close to the centre a family group measures is already covered
        private const int CircleScanLimit = 600;                  // most elements looked at

        // ---- notches, steps, cutouts and recesses that are part of the body's own geometry
        private const bool DetectBodyFeatures = true;
        private const double FeatureEdgeTolFt = 0.05;   // a face closer than ~15 mm to a side of the body is the side itself
        private const double MinFeatureFt = 0.1;        // ignore faces smaller than ~30 mm (chamfers, drips, grooves)
        private const int MaxFeatureFaces = 40;

        // Names are used ONLY to suggest a default label / default "measure to" for a detected family type.
        // The pop-up lets you change both, so a different naming convention never hides a dimension.
        private const string TubeNamePattern = @"CMS\s*(\d+)";          // "PPS_Dowel Tube (CMS1)" -> "CMS 1"
        private const string CmsLabelFormat = "CMS {0}";
        private const string SleeveNamePattern = @"sleeve|tube|duct|corrugat";
        private const string HookNamePattern = @"hock|hook|lifting|lifter|lift";

        private const bool DrawLinkLines = true;    // L-shaped lines joining each vertical tier to its horizontal row
        private const bool DrawLabelLine = true;    // line carrying each row out under its label
        private const bool ShowDiagnostics = true;  // technical details in the expandable part of the report

        private const double MinSegmentFt = 0.03;   // reject dimension segments shorter than ~9 mm
        private const double SamePositionFt = 0.01; // centres closer than ~3 mm count as the same position
        private static readonly bool DetectCorbelsByProtrusion = true; // also treat any embed sticking out past the column sides as a corbel
        private const double ProtrusionTolFt = 0.05;
        private const double GeomTolFt = 0.02;               // treat Z values closer than this as the same plane
        private const double SolidTolFt = 0.02;     // tolerance when classifying column solids / bars (~6 mm)
        private const double ClusterTolFt = 15.0 / 304.8;   // bars closer than ~15 mm count as one position
        private const double BarMatchToleranceMm = 60.0; // max distance between a tube centre and "its" rebar

        // Only used if the circle centre cannot be read from the tube geometry and the bounding box is used instead.
        private static readonly double TubeCentreInwardCorrectionMm = 0.0;

        // =====================================================================
        //  Working state
        // =====================================================================
        private Document _doc;
        private View _view;
        private double _scale;
        private XYZ _right, _up, _dir;
        private double _depth;
        private ElementId _textTypeId;
        private double _textHeight;
        private double _colMidX, _colMidY;
        private double _colLeftX, _colRightX;
        private XYZ _testOrigin;
        private GraphicsStyle _markerStyle;   // null = default (visible) line style
        private string _warnings = "";
        private string _lastReason = "";
        private bool _elevationRun;
        private readonly StringBuilder _diag = new StringBuilder();
        private readonly List<Tuple<Dimension, string>> _created = new List<Tuple<Dimension, string>>();
        private readonly List<string> _placed = new List<string>();
        private readonly List<string> _skipped = new List<string>();
        private readonly List<ElementId> _scope = new List<ElementId>();   // everything created by the dimension being placed
        private readonly HashSet<long> _hookSymbolIds = new HashSet<long>();
        private readonly List<ElementId> _markerIds = new List<ElementId>();                     // every marker line drawn
        private readonly Dictionary<string, Reference> _nativeCache = new Dictionary<string, Reference>();
        private readonly Dictionary<string, bool> _presetCache = new Dictionary<string, bool>();
        private int _nativeUsed, _markersUsed;

        // the part being dimensioned
        private Element _column;   // the body of the part: a family instance, or a system wall / floor
        private ColumnParts _parts;
        private FaceInfo _fLeft, _fRight, _fTop, _fBottom;
        private double _leftX, _rightX, _topY, _bottomY;
        private double _rowsBaseY, _tiersBaseX, _rowsLeftX, _rowsRightX;
        private int _hIdx, _vIdx;
        private List<BarSet> _barSets = new List<BarSet>();
        private bool _corbelGroupH, _corbelGroupV;   // a ticked corbel family row / tier already dimensions the corbel's outer faces / levels
        private readonly List<EnvBox> _envelope = new List<EnvBox>();   // body + corbels + blocks: a bar is a dowel only when it sticks out of ALL of them
        private int _memberAxis = -1;                                    // long axis of the part: 0 = view right, 1 = view up, 2 = view direction, -1 = no clear one

        // remembered between runs in the same Revit session (keyed by family / bar type name, so it carries over to other models)
        private static ColumnDimChoice _last = new ColumnDimChoice();
        private static readonly Dictionary<string, GroupMemory> _memory = new Dictionary<string, GroupMemory>();

        private static readonly Regex TubeRegex = new Regex(TubeNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex SleeveRegex = new Regex(SleeveNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex HookRegex = new Regex(HookNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex PicRegex = new Regex(PicNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex CouplerRegex = new Regex(CouplerNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex NotchRegex = new Regex(NotchNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex RecessRegex = new Regex(RecessNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex LedgeRegex = new Regex(LedgeNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex CorbelRegex = new Regex(CorbelNamePattern, RegexOptions.IgnoreCase);
        private static readonly Regex FeatureNameRegex = new Regex(
            PicNamePattern + "|" + CouplerNamePattern + "|" + NotchNamePattern + "|" + RecessNamePattern + "|" + LedgeNamePattern,
            RegexOptions.IgnoreCase);

        private double Off(double paperMm) => paperMm * _scale / 304.8;
        private XYZ P(double x, double y) => _right * x + _up * y + _dir * _depth;
        private double RowYAt(int i) => _rowsBaseY + Off(RowFirstMm + i * RowStepMm);
        private double TierXAt(int i) => _tiersBaseX - Off(RowFirstMm + i * RowStepMm);

        // =====================================================================
        //  Types
        // =====================================================================
        private class FaceInfo
        {
            public Reference Ref;
            public double Area;
            public XYZ Origin;
        }

        private class TubeCenter
        {
            public FamilyInstance Tube;
            public double X, Y;       // view coordinates (feet)
            public string Source;
            public double Z;          // world height (hooks)
            public string Region;     // for rebar points: body / left corbel / right corbel / top block / bottom block

            public bool Projecting;   // rebar: the bar sticks out of the part (a dowel bar)
            public int Axis;          // 0 = usable in rows and tiers, 1 = rows only (a position along the part), 2 = tiers only (a level)
            public Reference RefH;    // a face / plane to dimension to in rows (instead of a marker line)
            public Reference RefV;    // the same for tiers
            public bool NoNative;     // do not look for the family's centre plane (the point is not its centre)
            public bool NoNativeV;    // the same for tiers only (e.g. the Y of a "top edge" point; its X is still the centre)
            public double NativeTolMm; // rows: how far the family's centre plane may lie from this point (0 = the default; a hook's drawn symbol is not symmetrical)
        }

        private class SolidInfo
        {
            public Solid Solid;
            public double Volume;
            public double MinX = double.MaxValue, MaxX = double.MinValue, MinY = double.MaxValue, MaxY = double.MinValue;
            public double MinD = double.MaxValue, MaxD = double.MinValue;   // extent along the view direction
        }

        /// <summary>One solid of the whole assembly (body, corbel, block ...) as a box in view coordinates.</summary>
        /// <summary>A circle found in the geometry of an element, facing the view (view coordinates, feet).</summary>
        private class CircleHit
        {
            public double X, Y, R;
            public Element Source;
        }

        private class EnvBox
        {
            public double X0, X1, Y0, Y1;
            public double D0, D1;          // extent along the view direction (only when HasDepth)
            public bool HasDepth;
        }

        /// <summary>The column body and the projecting solids (corbels / blocks) seen in the view.</summary>
        private class ColumnParts
        {
            public FaceInfo Left, Right, Top, Bottom;                 // body faces
            public SolidInfo Body, LeftCorbel, RightCorbel, TopBlock, BottomBlock;
            public FaceInfo LeftCorbelOuter, RightCorbelOuter;        // outer faces of the side corbels
            public FaceInfo TopBlockTop, BottomBlockBottom;           // outer faces of the top / bottom blocks
            public FaceInfo TopBlockLeft, TopBlockRight, BottomBlockLeft, BottomBlockRight;
            public int OtherSolids;
            public List<FaceInfo> OtherLeftFaces = new List<FaceInfo>();   // left faces of solids that overlap the body in this view

            // separate family instances (corbel families, plates ...) that stick out past the column sides
            public List<FaceInfo> ProjectingLeft = new List<FaceInfo>();
            public List<FaceInfo> ProjectingRight = new List<FaceInfo>();
            public List<string> ProjectingNames = new List<string>();
            public double ProjMinX = double.MaxValue, ProjMaxX = double.MinValue, ProjMaxY = double.MinValue;

            public bool FamilySides;    // a corbel family (M_Rectangular Corbel ...) reaches past the sides of the body

            public bool HasSideProjections =>
                LeftCorbelOuter != null || RightCorbelOuter != null || OtherLeftFaces.Count > 0 ||
                ProjectingLeft.Count > 0 || ProjectingRight.Count > 0 || FamilySides;
            public bool HasEndProjections => TopBlockTop != null || BottomBlockBottom != null;
        }

        private enum GroupKind { Sleeve, Hook, Embed, Rebar, Feature }

        /// <summary>What a dimension is measured to. Hooks use the drawn (symbolic) slot, the rest use the geometry.</summary>
        private enum MeasureTo { Centre = 0, TopEdge = 1, HookSkipTop = 2, HookAll = 3, EndPlane = 4, Edges = 5 }

        /// <summary>
        /// One kind of element found in the selection: all instances of one embed family type, or all end-on bars of
        /// one rebar type in one place (corbels / blocks / column body).
        /// </summary>
        private class DetectedGroup
        {
            public string Key;                 // stable, name based - also used to remember the choices
            public GroupKind Kind;
            public string Title = "";          // shown in the pop-up
            public string Region = "";         // rebar only: body / corbels / blocks
            public string TypeName = "";       // rebar only: bar type name
            public int Count;
            public int SortRank;
            public int SortNumber = int.MaxValue;
            public string TypeKey = "";        // family + type: groups of one type that differ only by level share it (and its label)
            public string LevelKey = "";       // end-on tubes in an elevation: every level of one type shares this key (one tier for all levels)
            public int LevelNo;                // 1, 2, 3 ... counted from the bottom
            public bool IsCoupler;             // Bartec Groutec (E) / (L) / (S) and the other rebar couplers
            public bool IsCorbel;              // a corbel family: always dimensioned to its OUTER faces (both sides), like a ledge
            public bool IsCircleFallback;      // circles found in the geometry that no family or bar group covers (marker on the exact centre)
            public bool Precomputed;           // rebar and body features: the points come from the analysis, not from the pop-up
            public List<FamilyInstance> Instances = new List<FamilyInstance>();
            public List<TubeCenter> Points = new List<TubeCenter>();   // rebar: filled by the analysis; families: after the pop-up

            // what the user chose in the pop-up
            public bool WantH, WantV;
            public string Label = "";
            public MeasureTo Measure = MeasureTo.Centre;

            public bool IsHookMode => Measure == MeasureTo.HookSkipTop || Measure == MeasureTo.HookAll;

            /// <summary>Rebar and body features have one fixed way of being measured; the pop-up does not offer a choice.</summary>
            public bool FixedMeasure => Kind == GroupKind.Rebar || Precomputed || IsCorbel;
        }

        private class BarSet
        {
            public string TypeName = "";
            public double DiaMm;
            public List<TubeCenter> Points = new List<TubeCenter>();
        }

        /// <summary>What an elevation view offers on the left-hand vertical tiers (found with a dry run).</summary>
        private class ElevProbe
        {
            public bool Failed;
            public int Corbels, TopHooks, LowerHooks;
            public bool Dowel;
        }

        private class GroupMemory
        {
            public bool H, V;
            public string Label = "";
            public int Measure;
        }

        /// <summary>What kind of part is being dimensioned. Only changes the wording of the pop-up and messages.</summary>
        private enum PartKind { Column = 0, Wall = 1, Beam = 2, Other = 3 }

        private PartKind _partKind = PartKind.Column;

        private static string KindName(PartKind k)
        {
            switch (k)
            {
                case PartKind.Wall: return "wall";
                case PartKind.Beam: return "beam";
                case PartKind.Column: return "column";
                default: return "element";
            }
        }

        private static string KindTitle(PartKind k)
        {
            string n = KindName(k);
            return char.ToUpperInvariant(n[0]) + n.Substring(1);
        }

        private string PartName { get { return KindName(_partKind); } }

        /// <summary>One vertical tier waiting to be placed on the left of the part (elevation views).</summary>
        private class TierJob
        {
            public string Name;
            public int Seq;                         // tie-break: the order the tiers were collected in
            public double RowY = double.NaN;        // the row this tier is linked to (NaN = not linked)
            public double LinkStartY;
            public double LinkEndX;
            public Func<double, bool> Draw;         // places the dimension at the given tier x
        }


        // =====================================================================
        //  ENTRY POINT
        // =====================================================================
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            switch (view.ViewType)
            {
                case ViewType.Section:
                case ViewType.Detail:
                case ViewType.Elevation:
                case ViewType.FloorPlan:
                case ViewType.EngineeringPlan:
                case ViewType.CeilingPlan:
                    break;
                default:
                    TaskDialog.Show("Error", "Please run this command from a 2D assembly view (elevation or section).");
                    return Result.Failed;
            }

            try
            {
                // ---- 1. Pick the part to dimension
                Reference pick = uidoc.Selection.PickObject(ObjectType.Element, new SectionAssemblyFilter(),
                    "Select the part (column, wall, beam or assembly) to dimension in this view");
                Element picked = doc.GetElement(pick);

                InitState(doc, view);

                // ---- 2. Analyse it: members, main column body and its faces
                List<Element> members = CollectMembers(picked);
                Element mainColumn = FindMainColumn(members);
                if (mainColumn == null)
                {
                    TaskDialog.Show("Error",
                        "No main body (a family instance, wall or floor with solid geometry) was found in the selected part.\n" +
                        "Pick the element itself or its assembly.");
                    return Result.Failed;
                }
                _column = mainColumn;

                ColumnParts parts = AnalyseColumn(mainColumn);
                string kindHow;
                _partKind = ClassifyPart(mainColumn, parts, picked, out kindHow);
                FaceInfo left = parts.Left, right = parts.Right, top = parts.Top, bottom = parts.Bottom;
                if (left == null || right == null || top == null || bottom == null)
                    FindColumnFaces(mainColumn, out left, out right, out top, out bottom);

                if (left == null || right == null || top == null || bottom == null)
                {
                    string bodyInfo = DescribeBodyForError(mainColumn, members);
                    TaskDialog.Show("Error",
                        "Could not find all four faces of the " + PartName + " in this view.\n" +
                        $"Left: {(left != null)}, Right: {(right != null)}, Top: {(top != null)}, Bottom: {(bottom != null)}\n" +
                        bodyInfo + "\n" +
                        "Check that the view looks straight at the " + PartName + " (not rotated) and that it is visible in the view. " +
                        "If the body used above is not the panel itself (a hook, an embed, a bar ...), pick the panel or its assembly again.");
                    return Result.Failed;
                }

                _parts = parts;
                _fLeft = left; _fRight = right; _fTop = top; _fBottom = bottom;
                _leftX = left.Origin.DotProduct(_right);
                _rightX = right.Origin.DotProduct(_right);
                _topY = top.Origin.DotProduct(_up);
                _bottomY = bottom.Origin.DotProduct(_up);
                _colMidX = (_leftX + _rightX) / 2.0;
                _colMidY = (_topY + _bottomY) / 2.0;

                _diag.AppendLine($"Main body: {BodyTypeLabel(mainColumn)}. Body in view: " +
                                 $"{(_rightX - _leftX) * 304.8:0} x {(_topY - _bottomY) * 304.8:0} mm. Members analysed: {members.Count}.");
                DescribeParts(parts, _leftX, _topY);
                _diag.AppendLine($"Part type: {KindTitle(_partKind)} ({kindHow}).");

                // ---- 3. Pop-up built from the findings (re-opened when the view kind is switched in it)
                bool elevation = IsElevationView(view);
                List<DetectedGroup> groups;
                ColumnDimChoice choice = null, memory = null;

                while (true)
                {
                    groups = BuildGroups(members, mainColumn, parts, elevation);
                    DetectProjectingFamilies(groups, parts);
                    ComputeBases(members, elevation);
                    RefreshHookSet(groups);
                    ElevProbe probe = elevation ? ProbeElevation(members) : null;
                    List<string> barTypes = _barSets.Select(b => b.TypeName).ToList();

                    WF.DialogResult dr;
                    bool wantElevation;
                    PartKind wantKind;
                    using (DimensionForm form = new DimensionForm(_last, DescribeFindings(mainColumn, parts, groups),
                        groups, probe, parts, elevation, barTypes, _partKind))
                    {
                        dr = form.ShowDialog(new Win32Owner(commandData.Application.MainWindowHandle));
                        wantElevation = form.RequestedElevation;
                        wantKind = form.RequestedKind;
                        if (dr == WF.DialogResult.OK) choice = form.Read(out memory);
                    }

                    if (dr == WF.DialogResult.Retry) { elevation = wantElevation; _partKind = wantKind; continue; }
                    if (dr != WF.DialogResult.OK) return Result.Cancelled;
                    break;
                }

                _last = memory;
                SaveGroupMemory(groups, choice.IsElevation);
                if (!choice.AnyChosen(groups))
                {
                    TaskDialog.Show("Smart Dimensioning", "No dimensions were ticked - nothing to place.");
                    return Result.Cancelled;
                }

                // ---- 4. Positions of the ticked groups, then the dimensions
                RefreshHookSet(groups);      // the pop-up may have changed what is treated as a hook
                _elevationRun = choice.IsElevation;
                foreach (DetectedGroup g in groups)
                    if (g.WantH || g.WantV) ComputeGroupPoints(g, choice);

                return choice.IsElevation ? RunElevation(choice, groups, members) : RunSection(choice, groups, members);
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
            catch (Exception ex)
            {
                TaskDialog.Show("Revit API Error", ex.Message + "\n\n" + ex.StackTrace);
                return Result.Failed;
            }
        }

        // =====================================================================
        //  WHAT KIND OF PART IS IT?  (only used for the wording of the pop-up and messages)
        // =====================================================================

        private static readonly Regex WallNameRegex = new Regex(@"wall", RegexOptions.IgnoreCase);
        private static readonly Regex BeamNameRegex = new Regex(@"beam|girder|joist|lintel", RegexOptions.IgnoreCase);
        private static readonly Regex ColumnNameRegex = new Regex(@"column|(^|[^a-z])col([^a-z]|$)", RegexOptions.IgnoreCase);

        /// <summary>
        /// Column / wall / beam. Order: a single clear name match (family, type, assembly) -> proportions of the
        /// body -> Revit category. The pop-up lets the user override the result.
        /// </summary>
        private PartKind ClassifyPart(Element main, ColumnParts parts, Element picked, out string how)
        {
            List<string> names = new List<string>();
            try
            {
                names.AddRange(TypeNamesOf(main));
                if (picked != null && (picked is AssemblyInstance || picked.Id.Equals(main.Id))) names.Add(picked.Name);
                ElementId aid = main.AssemblyInstanceId;
                if (aid != null && aid != ElementId.InvalidElementId)
                {
                    Element asm = _doc.GetElement(aid);
                    if (asm != null) names.Add(asm.Name);
                }
            }
            catch { }

            string text = string.Join(" | ", names.Where(s => !string.IsNullOrWhiteSpace(s)));
            bool isWall = WallNameRegex.IsMatch(text);
            bool isBeam = BeamNameRegex.IsMatch(text);
            bool isColumn = ColumnNameRegex.IsMatch(text);
            if ((isWall ? 1 : 0) + (isBeam ? 1 : 0) + (isColumn ? 1 : 0) == 1)
            {
                how = "from the name '" + text + "'";
                return isWall ? PartKind.Wall : isBeam ? PartKind.Beam : PartKind.Column;
            }

            PartKind geo = KindFromGeometry(main, parts);
            if (geo != PartKind.Other)
            {
                how = "from the proportions of the body";
                return geo;
            }

            try
            {
                long cid = main.Category != null ? main.Category.Id.Value : -1;
                if (cid == (long)BuiltInCategory.OST_StructuralColumns || cid == (long)BuiltInCategory.OST_Columns)
                { how = "from the category"; return PartKind.Column; }
                if (cid == (long)BuiltInCategory.OST_StructuralFraming)
                { how = "from the category"; return PartKind.Beam; }
                if (cid == (long)BuiltInCategory.OST_Walls)
                { how = "from the category"; return PartKind.Wall; }
            }
            catch { }

            how = "could not be decided - generic wording used";
            return PartKind.Other;
        }

        /// <summary>
        /// Plate standing on its edge = wall; long and vertical = column; long and horizontal = beam.
        /// The extents are measured along the element's own axes when they are vertical / horizontal.
        /// </summary>
        private PartKind KindFromGeometry(Element main, ColumnParts parts)
        {
            try
            {
                List<XYZ> pts = new List<XYZ>();
                Solid solid = parts != null && parts.Body != null ? parts.Body.Solid : null;
                if (solid != null)
                {
                    foreach (Edge e in solid.Edges)
                    {
                        Curve c = e.AsCurve();
                        if (c == null) continue;
                        pts.Add(c.GetEndPoint(0));
                        pts.Add(c.GetEndPoint(1));
                    }
                }
                if (pts.Count == 0)
                {
                    BoundingBoxXYZ bb = main.get_BoundingBox(null);
                    if (bb == null) return PartKind.Other;
                    foreach (double x in new[] { bb.Min.X, bb.Max.X })
                        foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
                            foreach (double z in new[] { bb.Min.Z, bb.Max.Z })
                                pts.Add(new XYZ(x, y, z));
                }

                XYZ[] axes = { XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ };
                try
                {
                    Transform tf = BodyTransform(main);
                    if (tf != null && Math.Max(Math.Abs(tf.BasisX.Z), Math.Max(Math.Abs(tf.BasisY.Z), Math.Abs(tf.BasisZ.Z))) > 0.95)
                        axes = new[] { tf.BasisX, tf.BasisY, tf.BasisZ };
                }
                catch { }

                double[] size = new double[3];
                for (int i = 0; i < 3; i++)
                {
                    double mn = double.MaxValue, mx = double.MinValue;
                    foreach (XYZ p in pts)
                    {
                        double d = p.DotProduct(axes[i]);
                        if (d < mn) mn = d;
                        if (d > mx) mx = d;
                    }
                    size[i] = mx - mn;
                }

                int vi = 0;
                for (int i = 1; i < 3; i++)
                    if (Math.Abs(axes[i].Z) > Math.Abs(axes[vi].Z)) vi = i;

                double v = size[vi];
                List<double> hs = new List<double>();
                for (int i = 0; i < 3; i++) if (i != vi) hs.Add(size[i]);
                double hSmall = Math.Min(hs[0], hs[1]);

                double[] sorted = (double[])size.Clone();
                Array.Sort(sorted);
                double mid = sorted[1], big = sorted[2];
                if (mid < 1e-6) return PartKind.Other;

                if (hSmall <= v && hSmall <= 0.2 * mid && big <= 5.0 * mid) return PartKind.Wall;   // thin plate standing on its edge
                if (v <= hSmall && v <= 0.35 * mid) return PartKind.Other;         // slab-like, lying flat
                if (big >= 2.0 * mid) return Math.Abs(v - big) < 1e-9 ? PartKind.Column : PartKind.Beam;
                return PartKind.Other;
            }
            catch { return PartKind.Other; }
        }

        private void InitState(Document doc, View view)
        {
            _doc = doc;
            _view = view;
            _scale = Math.Max(1, view.Scale);
            _right = view.RightDirection;
            _up = view.UpDirection;
            _dir = view.ViewDirection;
            _depth = view.Origin.DotProduct(_dir);
            _markerStyle = null;
            _warnings = "";
            _lastReason = "";
            _diag.Clear();
            _created.Clear();
            _placed.Clear();
            _skipped.Clear();
            _scope.Clear();
            _hookSymbolIds.Clear();
            _markerIds.Clear();
            _nativeCache.Clear();
            _presetCache.Clear();
            _nativeUsed = 0;
            _markersUsed = 0;
            _barSets = new List<BarSet>();

            _textTypeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            double textSizeFt = 2.5 / 304.8;
            TextNoteType tnt = doc.GetElement(_textTypeId) as TextNoteType;
            Parameter sizeParam = tnt?.get_Parameter(BuiltInParameter.TEXT_SIZE);
            if (sizeParam != null && sizeParam.AsDouble() > 0) textSizeFt = sizeParam.AsDouble();
            _textHeight = textSizeFt * _scale;
        }

        // =====================================================================
        //  ANALYSIS - what is in the selected part?
        // =====================================================================

        /// <summary>
        /// Everything that belongs to the picked part: the assembly members (or the picked element itself),
        /// nested family components, and rebar hosted by those families.
        /// </summary>
        private List<Element> CollectMembers(Element picked)
        {
            Dictionary<long, Element> byId = new Dictionary<long, Element>();

            AssemblyInstance assembly = picked as AssemblyInstance;
            if (assembly == null && picked.AssemblyInstanceId != null &&
                picked.AssemblyInstanceId != ElementId.InvalidElementId)
                assembly = _doc.GetElement(picked.AssemblyInstanceId) as AssemblyInstance;

            if (assembly == null)
            {
                ElementId viewAssembly = _view.AssociatedAssemblyInstanceId;
                if (viewAssembly != null && viewAssembly != ElementId.InvalidElementId)
                    assembly = _doc.GetElement(viewAssembly) as AssemblyInstance;
            }

            if (assembly != null)
            {
                foreach (ElementId id in assembly.GetMemberIds()) AddMember(_doc.GetElement(id), byId);
            }
            else
            {
                AddMember(picked, byId);
            }

            // rebar hosted by the families (rebar is not always listed as an assembly member)
            foreach (FamilyInstance host in byId.Values.OfType<FamilyInstance>().ToList())
            {
                try
                {
                    Autodesk.Revit.DB.Structure.RebarHostData hostData =
                        Autodesk.Revit.DB.Structure.RebarHostData.GetRebarHostData(host);
                    if (hostData == null) continue;
                    foreach (Autodesk.Revit.DB.Structure.Rebar rb in hostData.GetRebarsInHost())
                        if (rb != null && !byId.ContainsKey(rb.Id.Value)) byId[rb.Id.Value] = rb;
                }
                catch { }
            }

            AddNearbyFeatures(byId);

            return byId.Values.ToList();
        }

        /// <summary>
        /// Embeds that belong to the part but are not in its assembly (couplers, PIC sleeves, notch / recess forms ...):
        /// found by name among the elements visible in this view, inside the bounding box of the body.
        /// </summary>
        private void AddNearbyFeatures(Dictionary<long, Element> byId)
        {
            try
            {
                Element body = FindMainColumn(byId.Values.ToList());
                if (body == null) return;
                BoundingBoxXYZ bb = body.get_BoundingBox(null);
                if (bb == null) return;

                double pad = 0.1;
                Outline outline = new Outline(bb.Min - new XYZ(CouplerSearchPadFt, CouplerSearchPadFt, CouplerSearchPadFt),
                                              bb.Max + new XYZ(CouplerSearchPadFt, CouplerSearchPadFt, CouplerSearchPadFt));

                // NOT OfClass(typeof(FamilyInstance)): that class filter can leave out subclasses such as rebar couplers.
                // Every element of the view near the body is looked at; only family instances with a feature name are kept.
                int added = 0;
                List<string> couplerNames = new List<string>();
                foreach (Element e in new FilteredElementCollector(_doc, _view.Id)
                    .WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(outline)))
                {
                    FamilyInstance fi = e as FamilyInstance;
                    if (fi == null || fi.Symbol == null || byId.ContainsKey(fi.Id.Value)) continue;
                    string nm = (fi.Symbol.FamilyName ?? "") + " " + (fi.Symbol.Name ?? "");
                    if (!FeatureNameRegex.IsMatch(nm)) continue;

                    bool coupler = CouplerRegex.IsMatch(nm);
                    if (!coupler && !BoxesNear(fi.get_BoundingBox(null), bb, pad)) continue;

                    AddMember(fi, byId);
                    added++;
                    if (coupler && !couplerNames.Contains(fi.Symbol.Name ?? "")) couplerNames.Add(fi.Symbol.Name ?? "");
                }
                if (added > 0)
                    _diag.AppendLine($"{added} coupler / PIC / notch / recess element(s) next to the body were not in the assembly and were added.");
                if (couplerNames.Count > 0)
                    _diag.AppendLine("Couplers found next to the body: " + string.Join(", ", couplerNames) + ".");
            }
            catch (Exception ex) { _diag.AppendLine("Search for embeds outside the assembly failed: " + ex.Message); }
        }

        /// <summary>True when box a lies within pad (feet) of box b, in model coordinates.</summary>
        private static bool BoxesNear(BoundingBoxXYZ a, BoundingBoxXYZ b, double pad)
        {
            if (a == null || b == null) return false;
            return a.Max.X >= b.Min.X - pad && a.Min.X <= b.Max.X + pad &&
                   a.Max.Y >= b.Min.Y - pad && a.Min.Y <= b.Max.Y + pad &&
                   a.Max.Z >= b.Min.Z - pad && a.Min.Z <= b.Max.Z + pad;
        }

        private void AddMember(Element e, Dictionary<long, Element> byId)
        {
            if (e == null || byId.ContainsKey(e.Id.Value)) return;
            byId[e.Id.Value] = e;

            FamilyInstance fi = e as FamilyInstance;
            if (fi == null) return;
            try
            {
                foreach (ElementId childId in fi.GetSubComponentIds()) AddMember(_doc.GetElement(childId), byId);
            }
            catch { }
        }

        /// <summary>
        /// The part's body = the biggest family instance of the part (by bounding box volume). A system wall or floor
        /// (a precast panel modelled with Revit's own Wall / Floor type) counts as a body too: it is not a family
        /// instance, but its faces are dimensioned in exactly the same way.
        /// </summary>
        private static Element FindMainColumn(List<Element> members)
        {
            Element best = null;
            double bestScore = -1;
            foreach (Element m in members)
            {
                if (!IsBodyCandidate(m)) continue;
                BoundingBoxXYZ bb = m.get_BoundingBox(null);
                if (bb == null) continue;
                XYZ d = bb.Max - bb.Min;
                double score = Math.Abs(d.X * d.Y * d.Z);
                if (m.Category != null && m.Category.Id.Value == (long)BuiltInCategory.OST_StructuralColumns)
                    score *= 1.25;    // only a tie-break towards real structural columns
                if (score > bestScore) { bestScore = score; best = m; }
            }
            return best;
        }

        /// <summary>Family instances (as always) and Revit's own walls and floors can be the body of a part.</summary>
        private static bool IsBodyCandidate(Element e)
        {
            return e is FamilyInstance || e is Wall || e is Floor;
        }

        /// <summary>Family name and type name of the body: a family instance's symbol, a wall's type, any other element's type.</summary>
        private static string[] TypeNamesOf(Element e)
        {
            try
            {
                FamilyInstance fi = e as FamilyInstance;
                if (fi != null)
                    return fi.Symbol != null ? new[] { fi.Symbol.FamilyName, fi.Symbol.Name } : new string[0];

                Wall w = e as Wall;
                if (w != null && w.WallType != null) return new[] { w.WallType.FamilyName, w.WallType.Name };

                ElementType et = e.Document != null ? e.Document.GetElement(e.GetTypeId()) as ElementType : null;
                if (et != null) return new[] { et.FamilyName, et.Name };
            }
            catch { }
            return new string[0];
        }

        private static string BodyTypeLabel(Element e)
        {
            return string.Join(" : ", TypeNamesOf(e).Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        private static Transform BodyTransform(Element e)
        {
            FamilyInstance fi = e as FamilyInstance;
            return fi != null ? fi.GetTransform() : null;
        }

        /// <summary>One line for the error pop-up: which element was used as the body and what its geometry gives in this view.</summary>
        private string DescribeBodyForError(Element body, List<Element> members)
        {
            try
            {
                string cat = body.Category != null ? body.Category.Name : "no category";
                int solids = 0, planar = 0, withRef = 0;
                Options opts = new Options { ComputeReferences = true, View = _view };
                foreach (GeometryObject o in FlattenGeometry(body.get_Geometry(opts)))
                {
                    Solid sd = o as Solid;
                    if (sd == null || sd.Faces.Size == 0) continue;
                    solids++;
                    foreach (Face f in sd.Faces)
                    {
                        PlanarFace pf = f as PlanarFace;
                        if (pf == null) continue;
                        planar++;
                        if (pf.Reference != null) withRef++;
                    }
                }
                string line = $"Body used: {cat} - {BodyTypeLabel(body)} (id {body.Id.Value}); {solids} solid(s), " +
                              $"{planar} planar face(s), {withRef} of them with a reference; {members.Count} member(s) in the part.";
                _diag.AppendLine(line);
                return line;
            }
            catch (Exception ex)
            {
                return "Body used: could not be described (" + ex.Message + ").";
            }
        }

        /// <summary>
        /// Lists every embed family type (grouped by family + type) and every rebar type with end-on bars
        /// (grouped by where the bars sit). This is what the pop-up is built from.
        /// </summary>
        private List<DetectedGroup> BuildGroups(List<Element> members, Element main, ColumnParts parts, bool elevation)
        {
            List<DetectedGroup> list = new List<DetectedGroup>();
            Dictionary<string, DetectedGroup> byKey = new Dictionary<string, DetectedGroup>();

            // what the bar test and the PIC / CMS test measure against (the whole assembly, the long axis of the part)
            _memberAxis = ComputeMemberAxis();
            BuildEnvelope(members, parts);

            // ---- PIC sleeves: one row per end plane (sleeves that end on the same plane share it), numbered from the left / bottom.
            //      A sleeve named for CMS as well is a CMS tube, unless it runs along the part (see IsPicSleeve).
            List<FamilyInstance> pics = members.OfType<FamilyInstance>()
                .Where(f => f.Symbol != null && !f.Id.Equals(main.Id) && IsPicSleeve(f))
                .OrderBy(f => f.Id.Value).ToList();
            HashSet<long> endOnPics;
            Dictionary<long, int> picNoOf = NumberPicSleeves(pics, elevation, out endOnPics);

            // ---- end-on tubes (circles) in an elevation: one group per tube type AND level, so each level is its own row
            Dictionary<long, int> levelNoOf = elevation ? NumberTubeLevels(members, main, picNoOf) : new Dictionary<long, int>();

            // ---- embed families
            foreach (Element m in members)
            {
                FamilyInstance fi = m as FamilyInstance;
                if (fi == null || fi.Symbol == null || fi.Id.Equals(main.Id)) continue;

                string famName = fi.Symbol.FamilyName ?? "";
                string typeName = fi.Symbol.Name ?? "";
                string typeKey = famName + "|" + typeName;
                string key = "FAM|" + typeKey;

                int picNo;
                if (!picNoOf.TryGetValue(fi.Id.Value, out picNo)) picNo = 0;
                if (picNo > 0) key += "|PIC" + picNo;

                int levelNo;
                if (!levelNoOf.TryGetValue(fi.Id.Value, out levelNo)) levelNo = 0;
                if (levelNo > 0) key += "|L" + levelNo;

                DetectedGroup g;
                if (!byKey.TryGetValue(key, out g))
                {
                    g = NewFamilyGroup(fi, key, famName, typeName, elevation, list.Count(x => x.Kind == GroupKind.Hook));
                    g.TypeKey = typeKey;
                    if (picNo > 0)
                    {
                        g.Title = "PIC " + picNo + "  -  " + g.Title;
                        g.Label = "PIC " + picNo;
                        g.SortNumber = picNo;
                        if (elevation && endOnPics.Contains(fi.Id.Value))
                        {
                            g.LevelNo = picNo;
                            g.LevelKey = "FAM|" + typeKey + "|PICLEVELS";    // every PIC level of this type shares one height tier
                        }
                    }
                    if (levelNo > 0)
                    {
                        g.Title += "  -  level " + levelNo;
                        g.LevelNo = levelNo;
                        g.LevelKey = "FAM|" + typeKey + "|LEVELS";           // every level of this type shares one height tier
                    }
                    byKey[key] = g;
                    list.Add(g);
                }
                g.Instances.Add(fi);
                g.Count++;
            }

            // ---- rebar: one group per bar type and place
            _barSets = GetBarSets(members);
            DescribeBarSets(_barSets);
            foreach (BarSet bs in _barSets)
            {
                foreach (TubeCenter b in bs.Points) b.Region = RegionOf(parts, b.X, b.Y);

                foreach (bool dowel in new[] { true, false })
                {
                    foreach (string region in new[] { "corbels", "blocks", "body" })
                    {
                        List<TubeCenter> pts = bs.Points.Where(b => b.Projecting == dowel && RegionClass(b.Region) == region).ToList();
                        if (pts.Count == 0) continue;

                        string bar = BarLabel(bs.DiaMm, bs.TypeName);
                        list.Add(new DetectedGroup
                        {
                            Key = "BAR|" + bs.TypeName + "|" + region + (dowel ? "|dowel" : ""),
                            Kind = GroupKind.Rebar,
                            Precomputed = true,
                            Region = region,
                            TypeName = bs.TypeName,
                            Count = pts.Count,
                            Points = pts,
                            Title = (dowel ? "Dowel bars " : "Rebar ") + bs.TypeName + " - " + RegionText(region) +
                                    " (" + pts.Count + (dowel ? " projecting)" : " end-on)"),
                            Label = dowel ? bar + "-DOWEL BAR" : (region == "body" ? bar + " BARS" : bar + " DOWEL BARS"),
                            SortRank = dowel ? -2 : (region == "corbels" ? 3 : region == "blocks" ? 4 : 5)
                        });
                    }
                }
            }

            // ---- notches, steps, cutouts and recesses that are part of the body itself
            if (DetectBodyFeatures) list.AddRange(BodyFeatureGroups());

            // ---- circles that no family or bar group covers: a marker is drawn on the exact centre of each circle
            list.AddRange(CircleFallbackGroups(members, main, list));

            list = list.OrderBy(g => g.SortRank).ThenBy(g => g.SortNumber).ThenBy(g => g.LevelNo)
                       .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();

            // two different sleeve / coupler types must not carry the same label (the levels of ONE type share it: CMS 2, CMS 2 ...)
            Dictionary<string, string> labelOwner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DetectedGroup g in list)
            {
                string lab = g.Label ?? "";
                string me = string.IsNullOrEmpty(g.TypeKey) ? g.Key : g.TypeKey;
                string owner;
                if (!labelOwner.TryGetValue(lab, out owner)) { labelOwner[lab] = me; continue; }
                if (owner == me) continue;
                if ((g.Kind == GroupKind.Sleeve || g.IsCoupler) && g.Instances.Count > 0)
                    g.Label = NameLabel(g.Instances[0]);
            }

            // choices remembered from an earlier run (same family / bar type names)
            foreach (DetectedGroup g in list)
            {
                GroupMemory mem;
                if (!_memory.TryGetValue((elevation ? "E|" : "S|") + g.Key, out mem)) continue;
                g.WantH = mem.H;
                g.WantV = mem.V;
                if (!string.IsNullOrWhiteSpace(mem.Label)) g.Label = mem.Label;
                if (!g.FixedMeasure) g.Measure = (MeasureTo)mem.Measure;
            }

            foreach (DetectedGroup g in list)
                _diag.AppendLine($"Detected: {g.Title} x{g.Count} [{g.Kind}] default label '{g.Label}'.");
            return list;
        }

        /// <summary>Default classification of a family type (only suggests the label and what to measure to).</summary>
        private DetectedGroup NewFamilyGroup(FamilyInstance fi, string key, string famName, string typeName,
            bool elevation, int hooksSoFar)
        {
            string both = famName + " " + typeName;
            DetectedGroup g = new DetectedGroup { Key = key, Title = FamilyTitle(famName, typeName) };

            // the TYPE name tells "CMS1" and "CMS2" apart, so it is tried before the family name
            Match cms = TubeRegex.Match(typeName);
            if (!cms.Success) cms = TubeRegex.Match(famName);

            if (IsPicSleeve(fi))
            {
                // PIC sleeve: dimensioned to the end plane that lies inside the part (BuildGroups numbers and labels it)
                g.Kind = GroupKind.Sleeve;
                g.SortRank = -1;
                g.Measure = MeasureTo.EndPlane;
                g.Label = "PIC";
            }
            else if (cms.Success)
            {
                int n;
                int.TryParse(cms.Groups[1].Value, out n);
                g.Kind = GroupKind.Sleeve;
                g.SortRank = 0;
                g.SortNumber = n > 0 ? n : int.MaxValue;
                g.Measure = elevation ? MeasureTo.TopEdge : MeasureTo.Centre;
                g.Label = string.Format(CmsLabelFormat, n);
            }
            else if (HookRegex.IsMatch(both))
            {
                g.Kind = GroupKind.Hook;
                g.SortRank = 1;
                g.Measure = MeasureTo.HookSkipTop;
                g.Label = hooksSoFar == 0 ? "L1" : NameLabel(fi);
            }
            else if (CouplerRegex.IsMatch(both))
            {
                g.Kind = GroupKind.Embed;
                g.IsCoupler = true;
                g.SortRank = 2;
                g.Measure = MeasureTo.Centre;
                g.Label = both.IndexOf("groutec", StringComparison.OrdinalIgnoreCase) >= 0 ? "GROUTEC COUPLER" : "COUPLER";
            }
            else if (NotchRegex.IsMatch(both))
            {
                g.Kind = GroupKind.Embed;
                g.SortRank = 6;
                g.Measure = MeasureTo.Edges;
                g.Label = "NOTCH";
            }
            else if (RecessRegex.IsMatch(both))
            {
                g.Kind = GroupKind.Embed;
                g.SortRank = 7;
                g.Measure = MeasureTo.Edges;
                g.Label = Regex.IsMatch(both, "recess|pocket", RegexOptions.IgnoreCase) ? "RECESS" : "CUTOUT";
            }
            else if (LedgeRegex.IsMatch(both))
            {
                g.Kind = GroupKind.Embed;
                g.SortRank = 6;
                g.Measure = MeasureTo.Edges;
                g.Label = "LEDGE";
            }
            else if (CorbelRegex.IsMatch(both))
            {
                // a corbel is dimensioned to its OUTER faces on both sides (and its top / bottom), never to its centre
                g.Kind = GroupKind.Embed;
                g.SortRank = 6;
                g.Measure = MeasureTo.Edges;
                g.Label = "CORBEL";
                g.IsCorbel = true;
            }
            else if (SleeveRegex.IsMatch(both))
            {
                g.Kind = GroupKind.Sleeve;
                g.SortRank = 0;
                g.Measure = elevation ? MeasureTo.TopEdge : MeasureTo.Centre;
                g.Label = NameLabel(fi);
            }
            else
            {
                g.Kind = GroupKind.Embed;
                g.SortRank = 2;
                g.Measure = MeasureTo.Centre;
                g.Label = NameLabel(fi);
            }
            return g;
        }

        private class FeatFace
        {
            public Reference Ref;
            public bool OnX;            // true: a face standing across the row direction (a position along the part); false: a level
            public int Sign;            // +1 / -1: which way the face looks
            public double Pos, Lo, Hi;  // position along its axis; its extent along the other axis
        }

        private static double OverlapFt(FeatFace a, FeatFace b)
        {
            return Math.Min(a.Hi, b.Hi) - Math.Max(a.Lo, b.Lo);
        }

        /// <summary>
        /// Notches, steps, cutouts and recesses that are part of the body's own geometry: every flat face inside the
        /// body that stands square to the view (not the body's four sides). Two faces that look at each other form an
        /// opening (cutout / recess); a face on its own is a notch or a step. They are dimensioned to the faces themselves.
        /// </summary>
        private List<DetectedGroup> BodyFeatureGroups()
        {
            List<DetectedGroup> result = new List<DetectedGroup>();
            if (_parts == null || _parts.Body == null) return result;

            List<FeatFace> faces = new List<FeatFace>();
            try
            {
                foreach (Face f in _parts.Body.Solid.Faces)
                {
                    PlanarFace pf = f as PlanarFace;
                    if (pf == null || pf.Reference == null) continue;
                    double nr = pf.FaceNormal.DotProduct(_right), nu = pf.FaceNormal.DotProduct(_up);
                    bool onX = Math.Abs(nr) >= 0.98, onY = Math.Abs(nu) >= 0.98;
                    if (!onX && !onY) continue;

                    double xLo = double.MaxValue, xHi = double.MinValue, yLo = double.MaxValue, yHi = double.MinValue;
                    foreach (CurveLoop loop in pf.GetEdgesAsCurveLoops())
                        foreach (Curve c in loop)
                            foreach (XYZ q in c.Tessellate())
                            {
                                double qx = q.DotProduct(_right), qy = q.DotProduct(_up);
                                if (qx < xLo) xLo = qx;
                                if (qx > xHi) xHi = qx;
                                if (qy < yLo) yLo = qy;
                                if (qy > yHi) yHi = qy;
                            }
                    if (xLo > xHi || yLo > yHi) continue;

                    if (onX)
                    {
                        double x = pf.Origin.DotProduct(_right);
                        if (x <= _leftX + FeatureEdgeTolFt || x >= _rightX - FeatureEdgeTolFt) continue;   // the side itself
                        if (yHi - yLo < MinFeatureFt) continue;
                        faces.Add(new FeatFace { Ref = pf.Reference, OnX = true, Sign = nr > 0 ? 1 : -1, Pos = x, Lo = yLo, Hi = yHi });
                    }
                    else
                    {
                        double y = pf.Origin.DotProduct(_up);
                        if (y <= _bottomY + FeatureEdgeTolFt || y >= _topY - FeatureEdgeTolFt) continue;
                        if (xHi - xLo < MinFeatureFt) continue;
                        faces.Add(new FeatFace { Ref = pf.Reference, OnX = false, Sign = nu > 0 ? 1 : -1, Pos = y, Lo = xLo, Hi = xHi });
                    }
                }
            }
            catch (Exception ex)
            {
                _diag.AppendLine("Notches / openings could not be read from the body: " + ex.Message);
                return result;
            }

            List<FeatFace> openings = new List<FeatFace>();
            List<FeatFace> steps = new List<FeatFace>();
            foreach (bool onX in new[] { true, false })
            {
                List<FeatFace> ax = faces.Where(f => f.OnX == onX).OrderBy(f => f.Pos).ToList();
                HashSet<FeatFace> used = new HashSet<FeatFace>();
                foreach (FeatFace a in ax)
                {
                    if (a.Sign != 1 || used.Contains(a)) continue;     // the near side of an opening looks into it
                    FeatFace mate = ax.FirstOrDefault(m => m.Sign == -1 && !used.Contains(m) && m.Pos - a.Pos > MinFeatureFt &&
                        OverlapFt(a, m) >= 0.5 * Math.Min(a.Hi - a.Lo, m.Hi - m.Lo));
                    if (mate == null) continue;
                    used.Add(a);
                    used.Add(mate);
                    openings.Add(a);
                    openings.Add(mate);
                }
                foreach (FeatFace a in ax)
                    if (!used.Contains(a)) steps.Add(a);
            }

            if (steps.Count > 0) result.Add(MakeFeatureGroup("FEAT|notch", "Notches / steps", "NOTCH", 6, steps));
            if (openings.Count > 0) result.Add(MakeFeatureGroup("FEAT|cutout", "Cutouts / recesses", "CUTOUT", 7, openings));
            return result;
        }

        private DetectedGroup MakeFeatureGroup(string key, string title, string label, int rank, List<FeatFace> faces)
        {
            DetectedGroup g = new DetectedGroup
            {
                Key = key,
                Kind = GroupKind.Feature,
                Precomputed = true,
                Label = label,
                SortRank = rank,
                Title = title + " (" + faces.Count + (faces.Count == 1 ? " face)" : " faces)")
            };

            foreach (FeatFace f in faces.Take(MaxFeatureFaces))
            {
                TubeCenter tc = new TubeCenter { Axis = f.OnX ? 1 : 2, NoNative = true, Source = key == "FEAT|notch" ? "notch face" : "opening face" };
                if (f.OnX) { tc.X = f.Pos; tc.Y = (f.Lo + f.Hi) / 2.0; tc.RefH = f.Ref; }
                else { tc.X = (f.Lo + f.Hi) / 2.0; tc.Y = f.Pos; tc.RefV = f.Ref; }
                g.Points.Add(tc);
            }
            g.Count = g.Points.Count;

            string list = string.Join("  ", g.Points.Select(c => c.Axis == 1
                ? $"x {(c.X - _leftX) * 304.8:0}" : $"y {(_topY - c.Y) * 304.8:0}"));
            _diag.AppendLine($"{g.Title}: mm from the left face (x) / top face (y): {list}");
            return g;
        }

        /// <summary>"Type  [Family]" - the type name (the part that tells similar embeds apart) comes first.</summary>
        private static string FamilyTitle(string famName, string typeName)
        {
            string fam = Regex.Replace(famName ?? "", @"\.rfa$", "", RegexOptions.IgnoreCase);
            fam = Regex.Replace(fam, @"\.\d{3,4}$", "");
            string typ = (typeName ?? "").Trim();
            if (typ.Length == 0 || string.Equals(typ, fam, StringComparison.OrdinalIgnoreCase)) return fam;
            return typ + "  [" + fam + "]";
        }

        private static string NameLabel(FamilyInstance fi)
        {
            string s = null;
            try
            {
                Parameter tm = fi.Symbol.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                if (tm != null) s = tm.AsString();
            }
            catch { }
            if (string.IsNullOrWhiteSpace(s)) s = fi.Symbol.Name;
            if (string.IsNullOrWhiteSpace(s)) s = fi.Symbol.FamilyName;
            return (s ?? "").Trim().ToUpperInvariant();
        }

        private static string RegionClass(string region)
        {
            if (region == "left corbel" || region == "right corbel") return "corbels";
            if (region == "top block" || region == "bottom block") return "blocks";
            return "body";
        }

        private string RegionText(string region)
        {
            if (region == "corbels") return "left / right corbels";
            if (region == "blocks") return "top / bottom blocks";
            return PartName + " body";
        }

        private static string BarLabel(double diaMm, string typeName)
        {
            if (diaMm > 0.5) return "T" + Math.Round(diaMm).ToString("0");
            return (typeName ?? "").ToUpperInvariant();
        }

        /// <summary>
        /// Separate family instances (corbel families, plates ...) that stick out past the column sides.
        /// They are offered through the CORBEL option and they widen the room kept free for the dimension rows.
        /// </summary>
        private void DetectProjectingFamilies(List<DetectedGroup> groups, ColumnParts p)
        {
            p.ProjectingLeft.Clear();
            p.ProjectingRight.Clear();
            p.ProjectingNames.Clear();
            p.ProjMinX = double.MaxValue;
            p.ProjMaxX = double.MinValue;
            p.ProjMaxY = double.MinValue;
            if (!DetectCorbelsByProtrusion) return;

            foreach (DetectedGroup g in groups)
            {
                if (g.Kind != GroupKind.Embed) continue;
                bool any = false;

                foreach (FamilyInstance fi in g.Instances)
                {
                    double rMin, rMax;
                    if (!TryGetExtents(fi, _right, out rMin, out rMax)) continue;
                    bool projectsLeft = rMin < _leftX - ProtrusionTolFt;
                    bool projectsRight = rMax > _rightX + ProtrusionTolFt;
                    if (!projectsLeft && !projectsRight) continue;

                    any = true;
                    if (projectsLeft)
                    {
                        p.ProjMinX = Math.Min(p.ProjMinX, rMin);
                        FaceInfo f = OuterFace(fi, true);
                        if (f != null) p.ProjectingLeft.Add(f);
                    }
                    if (projectsRight)
                    {
                        p.ProjMaxX = Math.Max(p.ProjMaxX, rMax);
                        FaceInfo f = OuterFace(fi, false);
                        if (f != null) p.ProjectingRight.Add(f);
                    }
                    double yMin, yMax;
                    if (TryGetExtents(fi, _up, out yMin, out yMax)) p.ProjMaxY = Math.Max(p.ProjMaxY, yMax);
                }
                if (any) p.ProjectingNames.Add(g.Title);
            }

            if (p.ProjectingNames.Count > 0)
                _diag.AppendLine("Projecting families: " + string.Join("; ", p.ProjectingNames) +
                                 $" ({p.ProjectingLeft.Count} left / {p.ProjectingRight.Count} right outer face(s)).");
        }

        /// <summary>Outer side face (left-most or right-most) of a family instance, as a dimensionable face.</summary>
        private FaceInfo OuterFace(FamilyInstance fi, bool leftSide)
        {
            try
            {
                Options opts = new Options { ComputeReferences = true, View = _view };
                GeometryElement ge = fi.get_Geometry(opts);
                FaceInfo best = null;
                double bestPos = 0;
                foreach (Solid s in GetSolids(ge))
                {
                    FaceInfo f = FaceOf(s, leftSide ? -_right : _right, !leftSide, _right);
                    if (f == null) continue;
                    double pos = f.Origin.DotProduct(_right);
                    if (best == null || (leftSide ? pos < bestPos : pos > bestPos)) { best = f; bestPos = pos; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>Where the dimension rows / tiers start, so they clear everything that sticks out of the column.</summary>
        private void ComputeBases(List<Element> members, bool elevation)
        {
            ColumnParts p = _parts;
            double leftEdge = _leftX;
            if (p.LeftCorbel != null) leftEdge = Math.Min(leftEdge, p.LeftCorbel.MinX);
            leftEdge = Math.Min(leftEdge, p.ProjMinX);

            double rightEdge = _rightX;
            if (p.RightCorbel != null) rightEdge = Math.Max(rightEdge, p.RightCorbel.MaxX);
            rightEdge = Math.Max(rightEdge, p.ProjMaxX);

            _tiersBaseX = leftEdge;
            _rowsLeftX = leftEdge;
            _rowsRightX = rightEdge;
            _colLeftX = _leftX;
            _colRightX = _rightX;

            if (elevation)
            {
                _rowsBaseY = Math.Max(_topY, ComputeAssemblyTopZ(members, _up, _topY));
                _testOrigin = P(_tiersBaseX - Off(RowFirstMm), _colMidY);
            }
            else
            {
                double by = _topY;
                if (p.TopBlock != null) by = Math.Max(by, p.TopBlock.MaxY);
                by = Math.Max(by, p.ProjMaxY);
                _rowsBaseY = by;
            }
        }

        private void RefreshHookSet(List<DetectedGroup> groups)
        {
            _hookSymbolIds.Clear();
            foreach (DetectedGroup g in groups)
            {
                if (g.Kind == GroupKind.Rebar || !g.IsHookMode) continue;
                foreach (FamilyInstance fi in g.Instances)
                    if (fi.Symbol != null) _hookSymbolIds.Add(fi.Symbol.Id.Value);
            }
        }

        /// <summary>
        /// Elevation views: which of the left-hand tiers have anything to dimension to. The embeds are harvested
        /// inside a transaction that is rolled back, so the model is not touched.
        /// </summary>
        private ElevProbe ProbeElevation(List<Element> members)
        {
            ElevProbe p = new ElevProbe();
            int diagLength = _diag.Length;
            try
            {
                using (Transaction t = new Transaction(_doc, "Smart Dimensioning - analysis"))
                {
                    t.Start();
                    try
                    {
                        List<Reference> topHook, lowerHooks, corbels;
                        Reference dowel;
                        HarvestBackViewEmbeds(members, _column, _bottomY, _topY, _fBottom.Ref, _fTop.Ref,
                            out topHook, out lowerHooks, out corbels, out dowel);
                        p.TopHooks = topHook.Count;
                        p.LowerHooks = lowerHooks.Count;
                        p.Corbels = corbels.Count;
                        p.Dowel = dowel != null;
                    }
                    finally { t.RollBack(); }
                }
            }
            catch (Exception ex)
            {
                p.Failed = true;
                _diag.AppendLine("Elevation analysis could not be completed (" + ex.Message + ") - all tiers are offered.");
                return p;
            }
            _diag.Length = diagLength;   // the real run repeats these lines
            return p;
        }

        private string DescribeFindings(Element column, ColumnParts p, List<DetectedGroup> groups)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append($"{KindTitle(_partKind)}: {BodyTypeLabel(column)}   -   body in this view {(_rightX - _leftX) * 304.8:0} x {(_topY - _bottomY) * 304.8:0} mm");

            List<string> proj = new List<string>();
            if (p.LeftCorbel != null) proj.Add("left corbel");
            if (p.RightCorbel != null) proj.Add("right corbel");
            if (p.TopBlock != null) proj.Add("top block");
            if (p.BottomBlock != null) proj.Add("bottom block");
            foreach (string n in p.ProjectingNames) proj.Add(n);
            sb.Append("\nProjections: " + (proj.Count > 0 ? string.Join(", ", proj) : "none"));

            List<DetectedGroup> fam = groups.Where(g => g.Kind != GroupKind.Rebar && g.Kind != GroupKind.Feature).ToList();
            List<DetectedGroup> bars = groups.Where(g => g.Kind == GroupKind.Rebar).ToList();
            List<DetectedGroup> feats = groups.Where(g => g.Kind == GroupKind.Feature).ToList();
            sb.Append($"\nFound: {fam.Count} embed type(s) / {fam.Sum(g => g.Count)} instance(s)   |   " +
                      $"{bars.Select(g => g.TypeName).Distinct().Count()} rebar type(s) / {bars.Sum(g => g.Count)} bar position(s)" +
                      (feats.Count > 0 ? $"   |   {feats.Sum(g => g.Count)} notch / step / opening face(s)" : ""));
            return sb.ToString();
        }

        private static void SaveGroupMemory(List<DetectedGroup> groups, bool elevation)
        {
            foreach (DetectedGroup g in groups)
                _memory[(elevation ? "E|" : "S|") + g.Key] = new GroupMemory
                {
                    H = g.WantH,
                    V = g.WantV,
                    Label = g.Label,
                    Measure = (int)g.Measure
                };
        }

        // =====================================================================
        //  Positions of a group (after the pop-up)
        // =====================================================================

        /// <summary>
        /// Points of a family group: centre of the geometry (circle centre when the tube faces the view),
        /// the top edge, or the centre of the drawn hook slot. Rebar groups already have their points.
        /// </summary>
        private void ComputeGroupPoints(DetectedGroup g, ColumnDimChoice choice)
        {
            if (g.Kind == GroupKind.Rebar || g.Precomputed) return;

            bool elevation = choice.IsElevation;
            g.Points = new List<TubeCenter>();

            if (g.IsHookMode)
            {
                List<TubeCenter> hp = HookPoints(g.Instances, elevation);
                if (g.Measure == MeasureTo.HookSkipTop) hp = DropTopHooks(hp);
                if (!elevation)
                {
                    int before = hp.Count;
                    hp = hp.Where(h => RegionOf(_parts, h.X, h.Y) == "body").ToList();
                    if (before != hp.Count)
                        _diag.AppendLine($"{g.Title}: {before - hp.Count} hook(s) outside the column body were ignored.");
                }
                g.Points = hp;
            }
            else
            {
                foreach (FamilyInstance fi in g.Instances)
                {
                    if (g.Measure == MeasureTo.Edges) { AddEdgePoints(g, fi); continue; }
                    if (g.Measure == MeasureTo.EndPlane && AddEndPlanePoint(g, fi)) continue;

                    double cx, cy;
                    string src;
                    bool got = TryGetCenter(fi, out cx, out cy, out src);

                    double mn, mx;
                    if (g.Measure == MeasureTo.TopEdge && !IsEndOnTube(fi) && TryGetExtents(fi, _up, out mn, out mx))
                    {
                        if (!got) cx = _colMidX;
                        cy = mx;
                        src = "top edge";
                        got = true;
                    }

                    if (!got)
                    {
                        _diag.AppendLine($"{g.Title}: no centre could be found for element id {fi.Id.Value}.");
                        continue;
                    }
                    g.Points.Add(new TubeCenter { Tube = fi, X = cx, Y = cy, Source = src, NoNativeV = src == "top edge" });
                }

                if (!elevation && !string.IsNullOrEmpty(choice.SnapBarType) && g.Measure == MeasureTo.Centre)
                    SnapToBars(g, choice.SnapBarType);
            }

            string list = string.Join("  ", g.Points.OrderBy(c => c.Y).ThenBy(c => c.X)
                .Select(c => $"({(c.X - _leftX) * 304.8:0},{(_topY - c.Y) * 304.8:0})"));
            _diag.AppendLine($"{g.Title}: {g.Points.Count} point(s) [{(g.Points.Count > 0 ? g.Points[0].Source : "-")}], " +
                             $"mm from the left face / top face: {list}");
        }

        /// <summary>Moves each point to the nearest bar of the chosen type (when one is within the tolerance).</summary>
        private void SnapToBars(DetectedGroup g, string barType)
        {
            BarSet bset = _barSets.FirstOrDefault(b => string.Equals(b.TypeName, barType, StringComparison.OrdinalIgnoreCase));
            if (bset == null) return;

            double tol = BarMatchToleranceMm / 304.8;
            int matched = 0;
            foreach (TubeCenter tc in g.Points)
            {
                TubeCenter nearest = null;
                double nd = double.MaxValue;
                foreach (TubeCenter b in bset.Points)
                {
                    double d = Math.Sqrt((b.X - tc.X) * (b.X - tc.X) + (b.Y - tc.Y) * (b.Y - tc.Y));
                    if (d < nd) { nd = d; nearest = b; }
                }
                if (nearest != null && nd <= tol)
                {
                    tc.X = nearest.X; tc.Y = nearest.Y; tc.Source = "rebar near tube";
                    tc.NoNative = true;    // the point is the bar's centre now, not the tube's
                    matched++;
                }
            }
            _diag.AppendLine($"{g.Title}: {matched} of {g.Points.Count} point(s) measured to a '{barType}' bar within {BarMatchToleranceMm:0} mm (the rest use their own centre).");
        }


        /// <summary>
        /// Notch / recess / cutout / ledge families: both sides of the element along the row (and its top and bottom
        /// along the tier), taken from the element's own faces.
        /// </summary>
        private void AddEdgePoints(DetectedGroup g, FamilyInstance fi)
        {
            double x0, x1, y0, y1;
            if (!TryGetViewExtents(fi, out x0, out x1, out y0, out y1))
            {
                _diag.AppendLine($"{g.Title}: no extents could be read for element id {fi.Id.Value}.");
                return;
            }
            double midX = (x0 + x1) / 2.0, midY = (y0 + y1) / 2.0;

            Reference xMinRef, xMaxRef, yMinRef, yMaxRef;
            double xMinPos, xMaxPos, yMinPos, yMaxPos;
            ExtremeFaces(fi, _right, out xMinRef, out xMinPos, out xMaxRef, out xMaxPos);
            ExtremeFaces(fi, _up, out yMinRef, out yMinPos, out yMaxRef, out yMaxPos);

            double ex0 = xMinRef != null ? xMinPos : x0, ex1 = xMaxRef != null ? xMaxPos : x1;
            double ey0 = yMinRef != null ? yMinPos : y0, ey1 = yMaxRef != null ? yMaxPos : y1;

            // a side that lies on the part's own side adds nothing: the row already measures to it
            if (Math.Abs(ex0 - _leftX) > SamePositionFt && Math.Abs(ex0 - _rightX) > SamePositionFt)
                g.Points.Add(new TubeCenter { Tube = fi, Axis = 1, X = ex0, Y = midY, RefH = xMinRef, NoNative = true, Source = "edge" });
            if (Math.Abs(ex1 - _leftX) > SamePositionFt && Math.Abs(ex1 - _rightX) > SamePositionFt)
                g.Points.Add(new TubeCenter { Tube = fi, Axis = 1, X = ex1, Y = midY, RefH = xMaxRef, NoNative = true, Source = "edge" });
            if (Math.Abs(ey0 - _bottomY) > SamePositionFt && Math.Abs(ey0 - _topY) > SamePositionFt)
                g.Points.Add(new TubeCenter { Tube = fi, Axis = 2, X = midX, Y = ey0, RefV = yMinRef, NoNative = true, Source = "edge" });
            if (Math.Abs(ey1 - _bottomY) > SamePositionFt && Math.Abs(ey1 - _topY) > SamePositionFt)
                g.Points.Add(new TubeCenter { Tube = fi, Axis = 2, X = midX, Y = ey1, RefV = yMaxRef, NoNative = true, Source = "edge" });
        }

        /// <summary>
        /// PIC sleeve lying across the part: the point is the sleeve's END PLANE on the inner side (the end that does not
        /// touch the part's own side), and its centre on the other axis. Returns false when the sleeve is end-on / squat.
        /// </summary>
        private bool AddEndPlanePoint(DetectedGroup g, FamilyInstance fi)
        {
            TubeCenter tc;
            bool alongX;
            if (!TryEndPlane(fi, out tc, out alongX)) return false;
            g.Points.Add(tc);
            return true;
        }

        private bool TryEndPlane(FamilyInstance fi, out TubeCenter tc, out bool alongX)
        {
            tc = null;
            alongX = false;
            double x0, x1, y0, y1;
            if (!TryGetViewExtents(fi, out x0, out x1, out y0, out y1)) return false;

            double w = x1 - x0, h = y1 - y0;
            alongX = w >= 1.5 * h && w > 0.3;
            bool alongY = h >= 1.5 * w && h > 0.3;
            if (!alongX && !alongY) return false;

            Reference minRef, maxRef;
            double minPos, maxPos;
            ExtremeFaces(fi, alongX ? _right : _up, out minRef, out minPos, out maxRef, out maxPos);

            double lo = alongX ? x0 : y0, hi = alongX ? x1 : y1;
            double a0 = alongX ? _leftX : _bottomY, a1 = alongX ? _rightX : _topY;
            bool innerIsMax = (lo - a0) <= (a1 - hi);      // it starts at the near side of the part: its far end is the inner end
            double pos = innerIsMax ? (maxRef != null ? maxPos : hi) : (minRef != null ? minPos : lo);
            Reference endRef = innerIsMax ? maxRef : minRef;

            double cx, cy;
            string src;
            if (!TryGetCenter(fi, out cx, out cy, out src)) { cx = (x0 + x1) / 2.0; cy = (y0 + y1) / 2.0; }

            tc = new TubeCenter { Tube = fi, Source = "end plane" };
            if (alongX) { tc.X = pos; tc.Y = cy; tc.RefH = endRef; }
            else { tc.X = cx; tc.Y = pos; tc.RefV = endRef; }
            return true;
        }

        /// <summary>
        /// PIC sleeves that end on the same plane share one row (PIC 1, PIC 2 ... counted from the left / bottom), the way
        /// a drawing shows them: one dimension per end plane, not one per sleeve. Sleeves seen end-on (circles) share a row
        /// per LEVEL in an elevation, and form one grid in a section; they are returned in endOn.
        /// </summary>
        private Dictionary<long, int> NumberPicSleeves(List<FamilyInstance> pics, bool elevation, out HashSet<long> endOn)
        {
            endOn = new HashSet<long>();
            List<Tuple<FamilyInstance, int, double, double>> items = new List<Tuple<FamilyInstance, int, double, double>>();
            foreach (FamilyInstance fi in pics)
            {
                TubeCenter tc;
                bool alongX;
                double cx, cy;
                string src;
                if (TryEndPlane(fi, out tc, out alongX))
                    items.Add(Tuple.Create(fi, alongX ? 0 : 1, alongX ? tc.X : tc.Y, 0.0));
                else if (TryGetCenter(fi, out cx, out cy, out src))
                {
                    endOn.Add(fi.Id.Value);                           // seen end-on: one row per level (elevation) / one grid (section)
                    items.Add(Tuple.Create(fi, 2, 0.0, elevation ? cy : 0.0));
                }
                else
                    items.Add(Tuple.Create(fi, 3, (double)fi.Id.Value, 0.0));
            }

            Dictionary<long, int> map = new Dictionary<long, int>();
            int no = 0;
            Tuple<FamilyInstance, int, double, double> first = null;
            foreach (var it in items.OrderBy(i => i.Item2).ThenBy(i => i.Item3).ThenBy(i => i.Item4))
            {
                bool same = first != null && first.Item2 == it.Item2 &&
                            Math.Abs(first.Item3 - it.Item3) <= SamePositionFt &&
                            (it.Item2 != 2 || Math.Abs(first.Item4 - it.Item4) <= ClusterTolFt);
                if (!same) { no++; first = it; }
                map[it.Item1.Id.Value] = no;
            }
            return map;
        }

        /// <summary>
        /// A PIC sleeve is a family named PIC. A sleeve whose name also says CMS ("CMS 2 ... PIC") is a CMS tube - the CMS
        /// test goes first - unless it actually runs along the part (a PIC sleeve in the end of a beam).
        /// </summary>
        private bool IsPicSleeve(FamilyInstance fi)
        {
            if (fi == null || fi.Symbol == null) return false;
            string fam = fi.Symbol.FamilyName ?? "";
            string typ = fi.Symbol.Name ?? "";
            if (!PicRegex.IsMatch(fam + " " + typ)) return false;
            if (!TubeRegex.IsMatch(typ) && !TubeRegex.IsMatch(fam)) return true;
            return RunsAlongMember(fi);
        }

        /// <summary>The axis (0 = view right, 1 = view up, 2 = view direction) that is clearly the longest of the three; -1 when none is.</summary>
        private static int LongAxis(double a, double b, double c, double ratio)
        {
            double[] v = { a, b, c };
            int best = 0;
            for (int i = 1; i < 3; i++)
                if (v[i] > v[best]) best = i;
            for (int i = 0; i < 3; i++)
                if (i != best && v[best] < ratio * v[i]) return -1;
            return v[best] > 0 ? best : -1;
        }

        /// <summary>The long axis of the part: the height of a column, the length of a beam.</summary>
        private int ComputeMemberAxis()
        {
            double ex = _rightX - _leftX, ey = _topY - _bottomY, ed = 0;
            double d0, d1;
            if (_parts != null && _parts.Body != null && _parts.Body.MinD <= _parts.Body.MaxD)
                ed = _parts.Body.MaxD - _parts.Body.MinD;
            else if (_column != null && TryGetExtents(_column, _dir, out d0, out d1))
                ed = d1 - d0;
            return LongAxis(ex, ey, ed, 1.5);
        }

        /// <summary>True when the family lies lengthwise along the long axis of the part (a sleeve running along a beam / up a column).</summary>
        private bool RunsAlongMember(FamilyInstance fi)
        {
            if (_memberAxis < 0) return false;
            double x0, x1, y0, y1;
            if (!TryGetViewExtents(fi, out x0, out x1, out y0, out y1)) return false;
            double d0, d1, ed = 0;
            if (TryGetExtents(fi, _dir, out d0, out d1)) ed = d1 - d0;
            return LongAxis(x1 - x0, y1 - y0, ed, 1.5) == _memberAxis;
        }

        /// <summary>A tube seen end-on: neither wide nor tall in the view (a circle), the opposite of TryEndPlane.</summary>
        private bool IsEndOnTube(FamilyInstance fi)
        {
            double x0, x1, y0, y1;
            if (!TryGetViewExtents(fi, out x0, out x1, out y0, out y1)) return false;
            double w = x1 - x0, h = y1 - y0;
            bool alongX = w >= 1.5 * h && w > 0.3;
            bool alongY = h >= 1.5 * w && h > 0.3;
            return !alongX && !alongY;
        }

        /// <summary>
        /// Elevation views: tubes seen end-on (the circles of CMS 2) are split by tube type and level, 1, 2, 3 ... from the
        /// bottom, so each level becomes its own row. A type that has only one level is left alone.
        /// </summary>
        private Dictionary<long, int> NumberTubeLevels(List<Element> members, Element main, Dictionary<long, int> picNoOf)
        {
            Dictionary<long, int> map = new Dictionary<long, int>();
            Dictionary<string, bool> sleeveType = new Dictionary<string, bool>();
            Dictionary<string, List<Tuple<FamilyInstance, double>>> byType = new Dictionary<string, List<Tuple<FamilyInstance, double>>>();

            foreach (FamilyInstance fi in members.OfType<FamilyInstance>().OrderBy(f => f.Id.Value))
            {
                if (fi.Symbol == null || fi.Id.Equals(main.Id) || picNoOf.ContainsKey(fi.Id.Value)) continue;
                string fam = fi.Symbol.FamilyName ?? "";
                string typ = fi.Symbol.Name ?? "";
                string typeKey = fam + "|" + typ;

                bool isSleeve;
                if (!sleeveType.TryGetValue(typeKey, out isSleeve))
                {
                    isSleeve = NewFamilyGroup(fi, "FAM|" + typeKey, fam, typ, true, 0).Kind == GroupKind.Sleeve;
                    sleeveType[typeKey] = isSleeve;
                }
                if (!isSleeve || !IsEndOnTube(fi)) continue;

                double cx, cy;
                string src;
                if (!TryGetCenter(fi, out cx, out cy, out src)) continue;

                List<Tuple<FamilyInstance, double>> list;
                if (!byType.TryGetValue(typeKey, out list))
                {
                    list = new List<Tuple<FamilyInstance, double>>();
                    byType[typeKey] = list;
                }
                list.Add(Tuple.Create(fi, cy));
            }

            foreach (KeyValuePair<string, List<Tuple<FamilyInstance, double>>> kv in byType)
            {
                Dictionary<long, int> levelOf = new Dictionary<long, int>();
                int level = 0;
                double start = 0;
                foreach (Tuple<FamilyInstance, double> t in kv.Value.OrderBy(x => x.Item2))
                {
                    if (level == 0 || t.Item2 - start > ClusterTolFt) { level++; start = t.Item2; }
                    levelOf[t.Item1.Id.Value] = level;
                }
                if (level < 2) continue;
                foreach (KeyValuePair<long, int> lv in levelOf) map[lv.Key] = lv.Value;
                _diag.AppendLine($"End-on tubes '{kv.Key.Replace("|", " : ")}': {kv.Value.Count} circle(s) on {level} level(s) - one row per level.");
            }
            return map;
        }

        /// <summary>The faces at both ends of an element along an axis (the face looking -axis at the low end, +axis at the high end).</summary>
        private void ExtremeFaces(FamilyInstance fi, XYZ axis, out Reference minRef, out double minPos,
            out Reference maxRef, out double maxPos)
        {
            minRef = maxRef = null;
            minPos = double.MaxValue;
            maxPos = double.MinValue;
            try
            {
                Options opts = new Options { ComputeReferences = true, View = _view, IncludeNonVisibleObjects = true };
                GeometryElement ge = fi.get_Geometry(opts);
                foreach (Solid s in GetSolids(ge))
                {
                    foreach (Face f in s.Faces)
                    {
                        PlanarFace pf = f as PlanarFace;
                        if (pf == null || pf.Reference == null) continue;
                        double n = pf.FaceNormal.DotProduct(axis);
                        if (Math.Abs(n) < 0.98) continue;
                        double pos = pf.Origin.DotProduct(axis);
                        if (n < 0 && pos < minPos) { minPos = pos; minRef = pf.Reference; }
                        if (n > 0 && pos > maxPos) { maxPos = pos; maxRef = pf.Reference; }
                    }
                }
            }
            catch { }
        }

        // =====================================================================
        //  Row / tier placement helpers
        // =====================================================================

        /// <summary>
        /// Runs ONE dimension (markers, dimension, label, lines). If it fails, everything it created is removed
        /// again, so a rejected dimension never leaves stray lines or labels behind. Returns true when it was placed.
        /// </summary>
        private bool Place(string name, Func<bool> action)
        {
            _scope.Clear();
            _lastReason = "";
            bool ok;
            try { ok = action(); }
            catch (Exception ex)
            {
                ok = false;
                _lastReason = ex.Message;
            }

            if (ok) { _scope.Clear(); return true; }

            DiscardScope();
            _skipped.Add(name + " - " + (string.IsNullOrEmpty(_lastReason) ? "not placed" : _lastReason));
            return false;
        }

        private void DiscardScope()
        {
            if (_scope.Count == 0) return;
            HashSet<long> ids = new HashSet<long>(_scope.Select(i => i.Value));
            _created.RemoveAll(c =>
            {
                try { return !c.Item1.IsValidObject || ids.Contains(c.Item1.Id.Value); }
                catch { return true; }
            });
            for (int i = _scope.Count - 1; i >= 0; i--)
            {
                try { if (_doc.GetElement(_scope[i]) != null) _doc.Delete(_scope[i]); }
                catch { }
            }
            _scope.Clear();
        }

        /// <summary>
        /// Horizontal row: required references plus any candidates Revit accepts. labelX = where the row's label starts.
        /// minExtra = how many candidates must be accepted for the row to be worth drawing.
        /// </summary>
        private bool PlaceHorizontal(string name, IEnumerable<Reference> required, IEnumerable<Reference> candidates,
            double rowY, double lineLeftX, double lineRightX, double labelX, string label, int minExtra)
        {
            List<Reference> req = required.ToList();
            Line line = Line.CreateBound(P(lineLeftX, rowY), P(lineRightX, rowY));
            ReferenceArray arr = BuildValidArray(req, candidates, line, name);
            if (arr.Size < req.Count + minExtra)
            {
                _lastReason = "nothing usable to dimension to";
                _diag.AppendLine($"{name} skipped: nothing usable to dimension to.");
                return false;
            }
            Dimension d = _doc.Create.NewDimension(_view, line, arr);
            if (d == null) { _lastReason = "Revit did not create the dimension"; return false; }
            _scope.Add(d.Id);
            LogDim(d, name);
            if (!string.IsNullOrWhiteSpace(label)) AddRowLabel(rowY, labelX, label);
            return true;
        }

        /// <summary>Vertical tier: required references plus any candidates Revit accepts. Optional rotated label above the top.</summary>
        private bool PlaceVertical(string name, IEnumerable<Reference> required, IEnumerable<Reference> candidates,
            double tierX, double lineBottomY, double lineTopY, string label, int minExtra)
        {
            List<Reference> req = required.ToList();
            Line line = Line.CreateBound(P(tierX, lineBottomY), P(tierX, lineTopY));
            ReferenceArray arr = BuildValidArray(req, candidates, line, name);
            if (arr.Size < req.Count + minExtra)
            {
                _lastReason = "nothing usable to dimension to";
                _diag.AppendLine($"{name} skipped: nothing usable to dimension to.");
                return false;
            }
            Dimension d = _doc.Create.NewDimension(_view, line, arr);
            if (d == null) { _lastReason = "Revit did not create the dimension"; return false; }
            _scope.Add(d.Id);
            LogDim(d, name);
            if (!string.IsNullOrWhiteSpace(label)) AddColumnLabel(tierX, lineTopY, label);
            return true;
        }

        /// <summary>L-shaped line: up from the tier to the row, then across to the start of the row.</summary>
        private void DrawLink(double tierX, double startY, double rowY, double endX)
        {
            _diag.AppendLine($"Link lines drawn (tier at {(tierX - _colMidX) * 304.8:0} mm from the column middle).");
            DrawLine(P(tierX, startY), P(tierX, rowY));
            DrawLine(P(tierX, rowY), P(endX, rowY));
        }

        /// <summary>
        /// Reference for the middle of the column: the family's own centre plane when Revit accepts it AND it gives
        /// two equal halves, otherwise a marker line placed exactly midway between the left and right faces.
        /// </summary>
        private Reference GetColumnCentreRef(Element body, FaceInfo left, FaceInfo right, Line line,
            double midX, double midY, out string how)
        {
            how = "";
            // a system wall / floor has no family centre plane: it goes straight to the marker line below
            FamilyInstance column = body as FamilyInstance;
            if (column != null)
            {
                try
                {
                    bool useLeftRight = Math.Abs(column.HandOrientation.DotProduct(_right)) >=
                                        Math.Abs(column.FacingOrientation.DotProduct(_right));
                    IList<Reference> list = column.GetReferences(useLeftRight
                        ? FamilyInstanceReferenceType.CenterLeftRight
                        : FamilyInstanceReferenceType.CenterFrontBack);

                    if (list != null && list.Count > 0)
                    {
                        ReferenceArray arr = new ReferenceArray();
                        arr.Append(left.Ref);
                        arr.Append(list[0]);
                        arr.Append(right.Ref);

                        List<double> segs;
                        if (TryDimensionSegments(arr, line, out segs) && segs.Count == 2 &&
                            Math.Abs(segs[0] - segs[1]) < 0.005 && segs.All(v => v >= MinSegmentFt))
                        {
                            how = "column centre plane";
                            return list[0];
                        }
                    }
                }
                catch { }
            }

            List<Reference> refs = MakeMarkerRefs(new List<TubeCenter> { new TubeCenter { X = midX, Y = midY } }, true);
            how = "marker line";
            return refs.Count > 0 ? refs[0] : null;
        }

        // =====================================================================
        //  The element's own centre plane
        // =====================================================================

        /// <summary>The reference to dimension a point to: a preset face / plane, else the family's own centre plane, else null (marker line).</summary>
        private Reference NativeRefFor(TubeCenter c, bool forRow)
        {
            Reference preset = forRow ? c.RefH : c.RefV;
            if (preset != null) return PresetUsable(preset, forRow, forRow ? c.X : c.Y) ? preset : null;   // null -> a marker at the exact position
            if (!UseNativeCentres || c.Tube == null || c.NoNative || (!forRow && c.NoNativeV)) return null;
            return NativeCentreRef(c.Tube, forRow ? _right : _up, forRow ? c.X : c.Y, forRow ? c.NativeTolMm : 0.0);
        }

        /// <summary>
        /// A face / plane picked from an element's geometry (a notch face, a sleeve's end plane ...) is only used when
        /// a trial dimension from the part's own face reads the expected distance. Some faces cannot be dimensioned in a
        /// view (e.g. the end face of a sleeve); the point then gets a marker line at the exact position instead.
        /// </summary>
        private bool PresetUsable(Reference r, bool forRow, double pos)
        {
            FaceInfo anchor = forRow ? _fLeft : _fBottom;
            double anchorPos = forRow ? _leftX : _bottomY;
            double expected = Math.Abs(pos - anchorPos);
            if (anchor == null || anchor.Ref == null || expected < MinSegmentFt) return true;   // cannot be tested: trust it

            string key = null;
            try { key = r.ConvertToStableRepresentation(_doc) + "|" + (forRow ? "x" : "y") + "|" + Math.Round(pos * 304.8).ToString("0"); }
            catch { }
            bool ok;
            if (key != null && _presetCache.TryGetValue(key, out ok)) return ok;

            Line line = forRow
                ? Line.CreateBound(P(_leftX, _topY + Off(RowFirstMm)), P(_rightX, _topY + Off(RowFirstMm)))
                : Line.CreateBound(P(_leftX - Off(RowFirstMm), _bottomY), P(_leftX - Off(RowFirstMm), _topY));
            ReferenceArray arr = new ReferenceArray();
            arr.Append(anchor.Ref);
            arr.Append(r);
            List<double> segs;
            ok = TryDimensionSegments(arr, line, out segs) && segs.Count == 1 &&
                 Math.Abs(segs[0] - expected) <= NativeCentreTolMm / 304.8;
            if (key != null) _presetCache[key] = ok;
            if (!ok) _diag.AppendLine($"A face / plane at {(forRow ? "x" : "y")} = {Math.Round(pos * 304.8):0} mm cannot be dimensioned in this view - a marker line is used there.");
            return ok;
        }

        private Reference NativeCentreRef(FamilyInstance fi, XYZ axis, double expectedPos, double tolMm)
        {
            bool alongX = Math.Abs(axis.DotProduct(_right)) > 0.5;
            string key = fi.Id.Value + "|" + (alongX ? "x" : "y") + "|" + Math.Round(expectedPos * 304.8).ToString("0") + "|" + tolMm.ToString("0");
            Reference cached;
            if (_nativeCache.TryGetValue(key, out cached)) return cached;

            Reference found = null;
            try { found = FindNativeCentre(fi, axis, expectedPos, tolMm); }
            catch (Exception ex) { _diag.AppendLine($"Centre plane of element {fi.Id.Value}: {ex.Message}"); }
            _nativeCache[key] = found;
            return found;
        }

        /// <summary>
        /// The family's Center (Left/Right), Center (Front/Back) or Center (Elevation) plane - whichever stands square
        /// to the measuring direction - accepted only when a trial dimension from the part's own face shows that it
        /// really lies at the measured centre. An off-centre plane is never used.
        /// </summary>
        private Reference FindNativeCentre(FamilyInstance fi, XYZ axis, double expectedPos, double tolMm)
        {
            bool alongX = Math.Abs(axis.DotProduct(_right)) > 0.5;
            FaceInfo anchor = alongX ? _fLeft : _fBottom;
            double anchorPos = alongX ? _leftX : _bottomY;
            double expected = Math.Abs(expectedPos - anchorPos);
            if (anchor == null || anchor.Ref == null || expected < MinSegmentFt) return null;

            XYZ hand = fi.HandOrientation, facing = fi.FacingOrientation;
            XYZ elev = hand.CrossProduct(facing);
            List<FamilyInstanceReferenceType> types = new List<FamilyInstanceReferenceType>();
            if (Math.Abs(hand.DotProduct(axis)) >= 0.95) types.Add(FamilyInstanceReferenceType.CenterLeftRight);
            if (Math.Abs(facing.DotProduct(axis)) >= 0.95) types.Add(FamilyInstanceReferenceType.CenterFrontBack);
            if (Math.Abs(elev.DotProduct(axis)) >= 0.95) types.Add(FamilyInstanceReferenceType.CenterElevation);
            if (types.Count == 0) return null;

            Line line = alongX
                ? Line.CreateBound(P(_leftX, _topY + Off(RowFirstMm)), P(_rightX, _topY + Off(RowFirstMm)))
                : Line.CreateBound(P(_leftX - Off(RowFirstMm), _bottomY), P(_leftX - Off(RowFirstMm), _topY));
            double tol = (tolMm > 0 ? tolMm : NativeCentreTolMm) / 304.8;

            foreach (FamilyInstanceReferenceType rt in types)
            {
                IList<Reference> list = null;
                try { list = fi.GetReferences(rt); } catch { }
                if (list == null) continue;

                int tried = 0;
                foreach (Reference r in list)
                {
                    if (tried++ >= 2) break;
                    ReferenceArray arr = new ReferenceArray();
                    arr.Append(anchor.Ref);
                    arr.Append(r);
                    List<double> segs;
                    if (TryDimensionSegments(arr, line, out segs) && segs.Count == 1 && Math.Abs(segs[0] - expected) <= tol)
                        return r;
                }
            }
            return null;
        }

        /// <summary>
        /// Marker lines are only drawn where an element has no centre plane. They must stay IN the view: Revit does not
        /// draw the segments of a dimension whose reference is a hidden element (the value and the dimension line vanish
        /// and only the text label is left). With '<Invisible lines>' nothing is needed. Only when that style was
        /// refused are the markers drawn in the background colour at the thinnest weight - still in the view.
        /// </summary>
        private void ConcealMarkers()
        {
            _diag.AppendLine($"References: {_nativeUsed} to the elements' own centre planes / faces, {_markersUsed} to marker lines.");
            if (_markerIds.Count == 0) return;
            if (_markerStyle != null)
            {
                _diag.AppendLine($"Marker lines ({_markerIds.Count}) use '<Invisible lines>' and stay in the view so that the dimensions to them are drawn.");
                return;
            }
            if (!WhiteOutMarkers) return;

            OverrideGraphicSettings ogs = new OverrideGraphicSettings();
            ogs.SetProjectionLineColor(new Color(255, 255, 255));
            ogs.SetProjectionLineWeight(1);
            int n = 0;
            foreach (ElementId id in _markerIds)
            {
                try { _view.SetElementOverrides(id, ogs); n++; }
                catch { }
            }
            _diag.AppendLine($"Marker lines drawn in the background colour (they stay in the view so that the dimensions to them are drawn): {n}.");
        }

        // =====================================================================
        //  Tube centres
        // =====================================================================

        /// <summary>
        /// Centre of the tube circle in view coordinates. Order of preference:
        /// circle/arc facing the view (Fine detail 3D geometry, then view geometry)
        /// -> solid edge extents -> bounding box -> location point.
        /// </summary>
        private bool TryGetCenter(FamilyInstance inst, out double cx, out double cy, out string source)
        {
            cx = cy = 0; source = "";
            try
            {
                Options[] optionSets =
                {
                    new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false, IncludeNonVisibleObjects = true },
                    new Options { View = _view, ComputeReferences = false, IncludeNonVisibleObjects = true }
                };

                bool haveExtents = false;
                double eMinX = 0, eMaxX = 0, eMinY = 0, eMaxY = 0;

                foreach (Options opts in optionSets)
                {
                    GeometryElement ge = inst.get_Geometry(opts);
                    Arc best = null;
                    double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
                    bool anyPoint = false;

                    foreach (GeometryObject o in FlattenGeometry(ge))
                    {
                        if (o is Arc a) Consider(a, ref best);
                        else if (o is Solid s && s.Faces.Size > 0)
                        {
                            foreach (Edge e in s.Edges)
                            {
                                if (e.AsCurve() is Arc ea) Consider(ea, ref best);
                                foreach (XYZ p in e.Tessellate())
                                {
                                    double x = p.DotProduct(_right), y = p.DotProduct(_up);
                                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                                    anyPoint = true;
                                }
                            }
                        }
                    }

                    // 1) circle facing the view: its centre is the true tube centre
                    if (best != null)
                    {
                        cx = best.Center.DotProduct(_right);
                        cy = best.Center.DotProduct(_up);
                        source = "circle centre";
                        return true;
                    }

                    if (anyPoint && !haveExtents)
                    {
                        haveExtents = true;
                        eMinX = minX; eMaxX = maxX; eMinY = minY; eMaxY = maxY;
                    }
                }

                // 2) middle of the solid's extents
                if (haveExtents)
                {
                    cx = (eMinX + eMaxX) / 2.0;
                    cy = (eMinY + eMaxY) / 2.0;
                    source = "solid extents";
                    return true;
                }

                // 3) middle of the element's bounding box, measured on the view axes
                double bx0, bx1, by0, by1;
                if (TryGetViewExtents(inst, out bx0, out bx1, out by0, out by1))
                {
                    cx = (bx0 + bx1) / 2.0;
                    cy = (by0 + by1) / 2.0;
                    source = "bounding box";
                    ApplyInwardCorrection(ref cx, ref cy);
                    return true;
                }

                // 4) family location point (last resort - it sits on the column face for these tubes)
                LocationPoint lp = inst.Location as LocationPoint;
                if (lp != null)
                {
                    cx = lp.Point.DotProduct(_right);
                    cy = lp.Point.DotProduct(_up);
                    source = "location point";
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>Bounding box of an element projected on the view's right / up axes.</summary>
        private bool TryGetViewExtents(Element e, out double x0, out double x1, out double y0, out double y1)
        {
            x0 = y0 = double.MaxValue; x1 = y1 = double.MinValue;
            BoundingBoxXYZ bb = e.get_BoundingBox(_view) ?? e.get_BoundingBox(null);
            if (bb == null) return false;
            Transform tf = bb.Transform ?? Transform.Identity;

            double[] xs = { bb.Min.X, bb.Max.X };
            double[] ys = { bb.Min.Y, bb.Max.Y };
            double[] zs = { bb.Min.Z, bb.Max.Z };
            foreach (double bx in xs)
                foreach (double by in ys)
                    foreach (double bz in zs)
                    {
                        XYZ pt = tf.OfPoint(new XYZ(bx, by, bz));
                        double px = pt.DotProduct(_right), py = pt.DotProduct(_up);
                        if (px < x0) x0 = px; if (px > x1) x1 = px;
                        if (py < y0) y0 = py; if (py > y1) y1 = py;
                    }
            return true;
        }

        private void ApplyInwardCorrection(ref double cx, ref double cy)
        {
            if (TubeCentreInwardCorrectionMm == 0.0) return;
            double corr = TubeCentreInwardCorrectionMm / 304.8;
            double dx = cx - _colMidX, dy = cy - _colMidY;
            if (Math.Abs(dx) >= Math.Abs(dy)) cx -= Math.Sign(dx) * corr;   // tube on a left/right face
            else cy -= Math.Sign(dy) * corr;                                 // tube on a top/bottom face
        }

        private void Consider(Arc arc, ref Arc best)
        {
            if (Math.Abs(arc.Normal.DotProduct(_dir)) < 0.95) return;   // must face the view
            if (best == null || arc.Radius > best.Radius) best = arc;
        }

        /// <summary>
        /// Groups positions that lie within ~15 mm of each other and keeps ONE bar per group.
        /// Used when several bars sit at almost the same position (e.g. 85 and 90 mm, or 150 and 152 mm):
        /// the extra bars would otherwise create tiny segments or pick the wrong one.
        /// </summary>
        private static List<TubeCenter> ClusterBy(List<TubeCenter> list, Func<TubeCenter, double> key,
            Func<TubeCenter, double> preference)
        {
            List<TubeCenter> result = new List<TubeCenter>();
            List<TubeCenter> cluster = new List<TubeCenter>();
            double last = 0;
            foreach (TubeCenter c in list.OrderBy(key))
            {
                if (cluster.Count > 0 && key(c) - last > ClusterTolFt)
                {
                    result.Add(cluster.OrderBy(preference).First());
                    cluster.Clear();
                }
                cluster.Add(c);
                last = key(c);
            }
            if (cluster.Count > 0) result.Add(cluster.OrderBy(preference).First());
            return result;
        }

        /// <summary>Positions along X (for horizontal rows). Within a group, the top-most bar wins.</summary>
        private static List<TubeCenter> HPos(List<TubeCenter> list)
        {
            return ClusterBy(list.Where(c => c.Axis != 2).ToList(), c => c.X, c => -c.Y);
        }

        /// <summary>Positions along Y (for vertical tiers). Within a group, the left-most bar wins.</summary>
        private static List<TubeCenter> VPos(List<TubeCenter> list)
        {
            return ClusterBy(list.Where(c => c.Axis != 1).ToList(), c => c.Y, c => c.X);
        }

        private static List<TubeCenter> DistinctBy(List<TubeCenter> list, Func<TubeCenter, double> key)
        {
            List<TubeCenter> result = new List<TubeCenter>();
            foreach (TubeCenter c in list.OrderBy(key))
            {
                if (result.Count == 0 || Math.Abs(key(c) - key(result[result.Count - 1])) > SamePositionFt)
                    result.Add(c);
            }
            return result;
        }

        // =====================================================================
        //  Centre marker lines (what we actually dimension to)
        // =====================================================================

        private DetailCurve CreateMarker(double x, double y, bool vertical, GraphicsStyle style)
        {
            double half = Off(MarkerHalfLengthMm);
            Line l = vertical
                ? Line.CreateBound(P(x, y - half), P(x, y + half))
                : Line.CreateBound(P(x - half, y), P(x + half, y));
            DetailCurve dc = _doc.Create.NewDetailCurve(_view, l);
            _scope.Add(dc.Id);
            _markerIds.Add(dc.Id);
            if (style != null) dc.LineStyle = style;
            return dc;
        }

        private static Reference MarkerRef(DetailCurve dc)
        {
            Reference r = null;
            try { r = dc.GeometryCurve?.Reference; } catch { }
            if (r == null)
            {
                try { r = new Reference(dc); } catch { }
            }
            return r;
        }

        /// <summary>
        /// Creates one marker per position and returns its reference.
        /// vertical = true  -> vertical marker, used by HORIZONTAL dimensions (measures X)
        /// vertical = false -> horizontal marker, used by VERTICAL dimensions (measures Y)
        /// </summary>
        private List<Reference> MakeMarkerRefs(List<TubeCenter> positions, bool vertical)
        {
            List<Reference> refs = new List<Reference>();
            List<TubeCenter> needMarker = new List<TubeCenter>();

            foreach (TubeCenter c in positions)
            {
                if (vertical && c.Axis == 2) continue;       // a level has no place in a row
                if (!vertical && c.Axis == 1) continue;      // a position along the part has no place in a tier

                // the element's own centre plane / face first; a marker line only where there is none
                Reference own = NativeRefFor(c, vertical);
                if (own != null) { refs.Add(own); _nativeUsed++; }
                else needMarker.Add(c);
            }
            if (needMarker.Count == 0) return refs;

            List<DetailCurve> markers = new List<DetailCurve>();
            foreach (TubeCenter c in needMarker)
            {
                try { markers.Add(CreateMarker(c.X, c.Y, vertical, _markerStyle)); }
                catch (Exception ex) { _diag.AppendLine($"Marker failed: {ex.Message}"); }
            }

            _doc.Regenerate();

            foreach (DetailCurve dc in markers)
            {
                Reference r = MarkerRef(dc);
                if (r != null) { refs.Add(r); _markersUsed++; }
            }
            return refs;
        }

        private GraphicsStyle FindInvisibleStyle()
        {
            foreach (GraphicsStyle gs in new FilteredElementCollector(_doc).OfClass(typeof(GraphicsStyle)).Cast<GraphicsStyle>())
            {
                Category c = gs.GraphicsStyleCategory;
                if (c == null || gs.GraphicsStyleType != GraphicsStyleType.Projection) continue;
                if (c.Name.IndexOf("invisible", StringComparison.OrdinalIgnoreCase) >= 0) return gs;
            }
            return null;
        }

        /// <summary>Test whether Revit will dimension to an invisible marker; otherwise fall back to a visible one.</summary>
        private void ChooseMarkerStyle(FaceInfo left, FaceInfo right, double leftX, double rightX, double topY, double sampleX, double sampleY)
        {
            _markerStyle = null;
            GraphicsStyle inv = FindInvisibleStyle();
            if (inv == null)
            {
                _diag.AppendLine("Marker lines: '<Invisible lines>' style not found - using the default (visible) line style.");
                return;
            }

            DetailCurve probe = null;
            bool ok = false;
            try
            {
                probe = CreateMarker(sampleX, sampleY, true, inv);
                _doc.Regenerate();
                Reference pr = MarkerRef(probe);
                if (pr != null)
                {
                    ReferenceArray arr = new ReferenceArray();
                    arr.Append(left.Ref);
                    arr.Append(pr);
                    arr.Append(right.Ref);
                    double rowY = topY + Off(RowFirstMm);
                    ok = TestDimension(arr, Line.CreateBound(P(leftX, rowY), P(rightX, rowY)));
                }
            }
            catch (Exception ex) { _diag.AppendLine($"Invisible marker test failed: {ex.Message}"); }
            finally
            {
                if (probe != null) { try { _doc.Delete(probe.Id); } catch { } }
            }

            if (ok)
            {
                _markerStyle = inv;
                _diag.AppendLine("Marker lines: Revit accepts '<Invisible lines>' - centre markers are invisible.");
            }
            else
            {
                _diag.AppendLine("Marker lines: Revit would not dimension to invisible lines - marker lines use the default style and are drawn in the background colour afterwards.");
            }
        }

        // =====================================================================
        //  Dimension validation (trial create -> read segments -> roll back)
        // =====================================================================

        private bool TryDimensionSegments(ReferenceArray refs, Line line, out List<double> segs)
        {
            segs = new List<double>();
            using (SubTransaction st = new SubTransaction(_doc))
            {
                st.Start();
                try
                {
                    Dimension d = _doc.Create.NewDimension(_view, line, refs);
                    if (d == null) return false;
                    _doc.Regenerate();
                    segs = ReadSegments(d);
                    return true;
                }
                catch { return false; }
                finally { st.RollBack(); }
            }
        }

        private static List<double> ReadSegments(Dimension d)
        {
            List<double> list = new List<double>();
            if (d.NumberOfSegments > 0)
            {
                foreach (DimensionSegment seg in d.Segments)
                    if (seg.Value.HasValue) list.Add(seg.Value.Value);
            }
            else if (d.Value.HasValue)
            {
                list.Add(d.Value.Value);
            }
            return list;
        }

        private bool TestDimension(ReferenceArray refs, Line line)
        {
            List<double> segs;
            if (!TryDimensionSegments(refs, line, out segs)) return false;
            return segs.All(v => v >= MinSegmentFt);
        }

        /// <summary>Adds centre references one at a time, keeping only those Revit accepts without a zero-length segment.</summary>
        private ReferenceArray BuildValidArray(IEnumerable<Reference> required, IEnumerable<Reference> candidates,
            Line line, string tag)
        {
            ReferenceArray arr = new ReferenceArray();
            foreach (Reference r in required) arr.Append(r);

            int total = 0, kept = 0;
            foreach (Reference c in candidates)
            {
                total++;
                ReferenceArray trial = new ReferenceArray();
                foreach (Reference r in arr) trial.Append(r);
                trial.Append(c);

                if (TestDimension(trial, line)) { arr = trial; kept++; }
            }
            _diag.AppendLine($"{tag}: {kept} of {total} centre line(s) accepted.");
            return arr;
        }

        private void LogDim(Dimension dim, string tag)
        {
            if (dim == null) return;
            _created.Add(Tuple.Create(dim, tag));
            _placed.Add(tag);
            try
            {
                _doc.Regenerate();
                string vals = string.Join(" | ", ReadSegments(dim).Select(v => (v * 304.8).ToString("0.#")));
                _diag.AppendLine($"{tag}: segments (mm) = {vals}");
            }
            catch (Exception ex) { _diag.AppendLine($"{tag}: could not read segments ({ex.Message})"); }
        }

        // =====================================================================
        //  Labels and lines
        // =====================================================================

        /// <summary>Label to the right of the right face, sitting on the row's dimension line.</summary>
        private void AddRowLabel(double rowY, double rightX, string text)
        {
            try
            {
                double h = _textHeight;
                double width = text.Length * h * 0.95;

                XYZ lineStart = P(rightX, rowY);
                XYZ textStart = lineStart + _right * Off(LabelGapMm);

                // TextNote insertion point is the top-left corner -> lift above the line
                CreateNote(textStart + _up * (h * 1.45), text, 0.0);

                if (DrawLabelLine)
                    DrawLine(lineStart, textStart + _right * (width + h * 0.5));
            }
            catch (Exception ex) { _warnings += $"- Label '{text}': {ex.Message}\n"; }
        }

        /// <summary>Rotated label above a vertical tier (overall width label).</summary>
        private void AddColumnLabel(double tierX, double topY, string text)
        {
            try
            {
                double h = _textHeight;
                double width = text.Length * h * 0.95;

                XYZ lineStart = P(tierX, topY);
                XYZ textStart = lineStart + _up * Off(LabelGapMm);

                CreateNote(textStart - _right * (h * 1.45), text, Math.PI / 2.0);

                if (DrawLabelLine)
                    DrawLine(lineStart, textStart + _up * (width + h * 0.5));
            }
            catch (Exception ex) { _warnings += $"- Label '{text}': {ex.Message}\n"; }
        }

        private void CreateNote(XYZ position, string text, double rotationRadians)
        {
            TextNoteOptions opts = new TextNoteOptions(_textTypeId)
            {
                HorizontalAlignment = HorizontalTextAlignment.Left,
                VerticalAlignment = VerticalTextAlignment.Top,
                Rotation = rotationRadians
            };
            TextNote note = TextNote.Create(_doc, _view.Id, position, text, opts);
            _scope.Add(note.Id);
        }

        private void DrawLine(XYZ a, XYZ b)
        {
            if (a.DistanceTo(b) < 0.01) return;
            DetailCurve dc = _doc.Create.NewDetailCurve(_view, Line.CreateBound(a, b));
            _scope.Add(dc.Id);
        }

        // =====================================================================
        //  Column faces
        // =====================================================================

        private static IEnumerable<GeometryObject> FlattenGeometry(GeometryElement ge, int depth = 0)
        {
            if (ge == null) yield break;
            foreach (GeometryObject go in ge)
            {
                if (go is GeometryInstance gi)
                {
                    if (depth >= 3) continue;
                    foreach (GeometryObject inner in FlattenGeometry(gi.GetInstanceGeometry(), depth + 1))
                        yield return inner;
                }
                else
                {
                    yield return go;
                }
            }
        }

        /// <summary>
        /// The four side faces of the column body as seen in the view. The largest face in each direction
        /// is used, so a wider head block or small recesses never get picked by mistake.
        /// </summary>
        private void FindColumnFaces(Element column, out FaceInfo left, out FaceInfo right,
            out FaceInfo top, out FaceInfo bottom)
        {
            left = right = top = bottom = null;
            Options opts = new Options { ComputeReferences = true, View = _view };
            GeometryElement ge = column.get_Geometry(opts);
            if (ge == null) return;

            foreach (GeometryObject o in FlattenGeometry(ge))
            {
                if (!(o is Solid solid) || solid.Faces.Size == 0) continue;
                foreach (Face f in solid.Faces)
                {
                    if (!(f is PlanarFace pf) || pf.Reference == null) continue;

                    double dr = pf.FaceNormal.DotProduct(_right);
                    double du = pf.FaceNormal.DotProduct(_up);

                    if (dr < -0.95) Keep(ref left, pf);
                    else if (dr > 0.95) Keep(ref right, pf);
                    else if (du > 0.95) Keep(ref top, pf);
                    else if (du < -0.95) Keep(ref bottom, pf);
                }
            }
        }

        private static void Keep(ref FaceInfo slot, PlanarFace pf)
        {
            if (slot == null || pf.Area > slot.Area)
                slot = new FaceInfo { Ref = pf.Reference, Area = pf.Area, Origin = pf.Origin };
        }

        /// <summary>Elevation = the view looks sideways at a vertical column; section / plan = it looks along the column.</summary>
        private static bool IsElevationView(View v)
        {
            return Math.Abs(v.ViewDirection.Z) < 0.7;
        }


        // =====================================================================
        //  SECTION / PLAN VIEWS
        // =====================================================================

        /// <summary>
        /// Horizontal rows stack above the part, vertical tiers to its left, nearest first:
        /// the ticked groups (in pop-up order), CORBEL, centre, overall length / width (outermost).
        /// </summary>
        private Result RunSection(ColumnDimChoice choice, List<DetectedGroup> groups, List<Element> members)
        {
            List<DetectedGroup> chosen = groups.Where(g => g.WantH || g.WantV).ToList();
            _corbelGroupH = chosen.Any(g => g.IsCorbel && g.WantH);
            _corbelGroupV = chosen.Any(g => g.IsCorbel && g.WantV);

            using (Transaction t = new Transaction(_doc, "Smart Dimensioning - section"))
            {
                t.Start();

                bool needMarkers = chosen.Count > 0 || choice.CentreLength || choice.CentreVertical || choice.Corbel;
                if (needMarkers)
                    ChooseMarkerStyle(_fLeft, _fRight, _leftX, _rightX, _topY, _colMidX, _colMidY);

                _hIdx = 0;
                _vIdx = 0;

                foreach (DetectedGroup g in chosen) PlaceSectionGroup(g);

                if (choice.Corbel) PlaceCorbelSection(choice);
                if (choice.CentreLength || choice.CentreVertical) PlaceCentreSection(choice);

                if (choice.OverallLength)
                {
                    double ovRowY = RowYAt(_hIdx);
                    Place("Overall length", () =>
                        PlaceHorizontal("Overall length", new[] { _fLeft.Ref, _fRight.Ref }, new Reference[0],
                            ovRowY, _leftX, _rightX, _rightX, choice.LengthLabel, 0));
                }

                if (choice.OverallWidth)
                {
                    double ovTierX = TierXAt(_vIdx);
                    Place("Overall width", () =>
                        PlaceVertical("Overall width", new[] { _fTop.Ref, _fBottom.Ref }, new Reference[0],
                            ovTierX, _bottomY, _topY, choice.WidthLabel, 0));
                }

                ConcealMarkers();

                t.Commit();
            }

            FinishReport();
            return Result.Succeeded;
        }

        private void PlaceSectionGroup(DetectedGroup g)
        {
            if (g.Points.Count == 0)
            {
                _diag.AppendLine($"{g.Title} skipped: no positions were found in this view.");
                _skipped.Add(g.Title + " - no positions found in this view");
                return;
            }

            if (g.Kind == GroupKind.Rebar && g.Region == "blocks") PlaceBlockGroup(g);
            else if (g.Kind == GroupKind.Rebar && g.Region == "corbels") PlaceCorbelBarGroup(g);
            else PlaceBodyGroup(g);
        }

        /// <summary>Embeds / bars inside the column body: a row of centres across the body and a tier of centres down it.</summary>
        private void PlaceBodyGroup(DetectedGroup g)
        {
            List<TubeCenter> pts = g.Points;
            double rowY = RowYAt(_hIdx);
            double tierX = TierXAt(_vIdx);
            bool hOk = false, vOk = false;

            if (g.WantH)
            {
                string name = g.Title + " horizontal";
                double rowL, rowR;
                RowExtent(pts, out rowL, out rowR);
                hOk = Place(name, () =>
                    PlaceHorizontal(name, new[] { _fLeft.Ref, _fRight.Ref }, MakeMarkerRefs(HPos(pts), true),
                        rowY, rowL, rowR, rowR, g.Label, 1));
                if (hOk) _hIdx++;
            }

            if (g.WantV)
            {
                string name = g.Title + " vertical";
                vOk = Place(name, () =>
                    PlaceVertical(name, new[] { _fTop.Ref, _fBottom.Ref }, MakeMarkerRefs(VPos(pts), false),
                        tierX, _bottomY, _topY, g.WantH ? null : g.Label, 1));
                if (vOk) _vIdx++;
            }

            if (DrawLinkLines && hOk && vOk)
                Place(g.Title + " link lines", () => { DrawLink(tierX, _topY, rowY, _leftX); return true; });
        }

        /// <summary>Bars in the left / right corbels: the row also measures to the outer faces of the corbels.</summary>
        private void PlaceCorbelBarGroup(DetectedGroup g)
        {
            List<TubeCenter> pts = g.Points;
            double rowY = RowYAt(_hIdx);
            double tierX = TierXAt(_vIdx);
            bool hOk = false, vOk = false;

            if (g.WantH)
            {
                string name = g.Title + " horizontal";
                hOk = Place(name, () =>
                {
                    List<Reference> cands = new List<Reference>();
                    if (_parts.LeftCorbelOuter != null) cands.Add(_parts.LeftCorbelOuter.Ref);
                    if (_parts.RightCorbelOuter != null) cands.Add(_parts.RightCorbelOuter.Ref);
                    cands.AddRange(MakeMarkerRefs(HPos(pts), true));
                    return PlaceHorizontal(name, new[] { _fLeft.Ref, _fRight.Ref }, cands,
                        rowY, _rowsLeftX, _rowsRightX, _rowsRightX, g.Label, 1);
                });
                if (hOk) _hIdx++;
            }

            if (g.WantV)
            {
                string name = g.Title + " vertical";
                vOk = Place(name, () =>
                    PlaceVertical(name, new[] { _fTop.Ref, _fBottom.Ref }, MakeMarkerRefs(VPos(pts), false),
                        tierX, _bottomY, _topY, g.WantH ? null : g.Label, 1));
                if (vOk) _vIdx++;
            }

            if (DrawLinkLines && hOk && vOk)
                Place(g.Title + " link lines", () => { DrawLink(tierX, _topY, rowY, _rowsLeftX); return true; });
        }

        /// <summary>Bars in the top / bottom blocks: one shared vertical tier, one row per block (bottom block nearest).</summary>
        private void PlaceBlockGroup(DetectedGroup g)
        {
            List<TubeCenter> topBars = g.Points.Where(b => b.Region == "top block").ToList();
            List<TubeCenter> bottomBars = g.Points.Where(b => b.Region == "bottom block").ToList();
            double linkStartY = _parts.TopBlock != null ? Math.Max(_topY, _parts.TopBlock.MaxY) : _topY;
            double tierX = TierXAt(_vIdx);
            bool tierOk = false;

            if (g.WantV)
            {
                string name = g.Title + " vertical";
                tierOk = Place(name, () =>
                {
                    List<Reference> cands = new List<Reference>();
                    if (_parts.TopBlockTop != null) cands.Add(_parts.TopBlockTop.Ref);
                    if (_parts.BottomBlockBottom != null) cands.Add(_parts.BottomBlockBottom.Ref);
                    List<TubeCenter> both = new List<TubeCenter>(topBars);
                    both.AddRange(bottomBars);
                    cands.AddRange(MakeMarkerRefs(VPos(both), false));
                    return PlaceVertical(name, new[] { _fTop.Ref, _fBottom.Ref }, cands,
                        tierX, _bottomY, _topY, g.WantH ? null : g.Label, 1);
                });
                if (tierOk) _vIdx++;
            }

            if (g.WantH)
            {
                if (bottomBars.Count > 0)
                    PlaceBlockRow(g.Title + " (bottom block) horizontal", bottomBars,
                        _parts.BottomBlockLeft, _parts.BottomBlockRight, tierOk, tierX, linkStartY, g.Label);
                if (topBars.Count > 0)
                    PlaceBlockRow(g.Title + " (top block) horizontal", topBars,
                        _parts.TopBlockLeft, _parts.TopBlockRight, tierOk, tierX, linkStartY, g.Label);
            }
        }

        private void PlaceBlockRow(string name, List<TubeCenter> bars, FaceInfo blockLeft, FaceInfo blockRight,
            bool tierOk, double tierX, double linkStartY, string label)
        {
            double rowY = RowYAt(_hIdx);
            bool ok = Place(name, () =>
            {
                List<Reference> cands = new List<Reference>();
                if (blockLeft != null) cands.Add(blockLeft.Ref);
                if (blockRight != null) cands.Add(blockRight.Ref);
                cands.AddRange(MakeMarkerRefs(HPos(bars), true));
                return PlaceHorizontal(name, new[] { _fLeft.Ref, _fRight.Ref }, cands,
                    rowY, _leftX, _rightX, _rightX, label, 1);
            });
            if (!ok) return;
            _hIdx++;
            if (tierOk && DrawLinkLines)
                Place(name + " link lines", () => { DrawLink(tierX, linkStartY, rowY, _leftX); return true; });
        }

        /// <summary>
        /// CORBEL: the OUTER geometry of the side corbels (row) and of the top / bottom blocks (tier), like a ledge:
        /// the outer face when Revit accepts it, otherwise a marker line at the exact outer position.
        /// </summary>
        private void PlaceCorbelSection(ColumnDimChoice choice)
        {
            List<TubeCenter> outerH = _corbelGroupH ? new List<TubeCenter>() : CorbelOuterPoints();
            List<TubeCenter> outerV = _corbelGroupV ? new List<TubeCenter>() : CorbelOuterPointsV();
            bool haveSides = outerH.Count > 0;
            bool haveEnds = outerV.Count > 0;
            if (!haveSides && !haveEnds)
            {
                if (_corbelGroupH || _corbelGroupV)
                {
                    _diag.AppendLine("CORBEL option not drawn twice: the ticked corbel family row already dimensions the outer faces.");
                }
                else
                {
                    _diag.AppendLine("CORBEL skipped: no projecting corbels or blocks were found on the " + PartName + ".");
                    _skipped.Add("CORBEL - no projecting corbels or blocks were found");
                }
                return;
            }

            double crRowY = RowYAt(_hIdx);
            double crTierX = TierXAt(_vIdx);
            bool crH = false, crV = false;

            if (haveSides)
            {
                crH = Place("Corbel horizontal", () =>
                    PlaceHorizontal("Corbel horizontal", new[] { _fLeft.Ref, _fRight.Ref }, MakeMarkerRefs(outerH, true),
                        crRowY, _rowsLeftX, _rowsRightX, _rowsRightX, choice.CorbelLabel, 1));
                if (crH) _hIdx++;
            }

            if (haveEnds)
            {
                crV = Place("Corbel vertical", () =>
                    PlaceVertical("Corbel vertical", new[] { _fTop.Ref, _fBottom.Ref }, MakeMarkerRefs(outerV, false),
                        crTierX, _bottomY, _topY, haveSides ? null : choice.CorbelLabel, 1));
                if (crV) _vIdx++;
            }

            if (DrawLinkLines && crH && crV)
                Place("Corbel link lines", () => { DrawLink(crTierX, _rowsBaseY, crRowY, _rowsLeftX); return true; });
        }

        /// <summary>
        /// The OUTER geometry of everything that projects past the sides of the body (corbel solids, corbel families,
        /// plates ...): one point at the outermost left and one at the outermost right position. The outer face is the
        /// reference when Revit accepts it; otherwise a marker line is drawn at the exact position - the way a ledge works.
        /// </summary>
        private List<TubeCenter> CorbelOuterPoints()
        {
            List<TubeCenter> pts = new List<TubeCenter>();
            ColumnParts p = _parts;
            if (p == null) return pts;

            double tol = SamePositionFt;
            double leftX = _leftX, rightX = _rightX;
            Reference leftRef = null, rightRef = null;

            // faces first (they carry a reference), then plain positions that reach further out
            List<FaceInfo> faces = new List<FaceInfo>();
            faces.Add(p.LeftCorbelOuter);
            faces.Add(p.RightCorbelOuter);
            faces.AddRange(p.OtherLeftFaces);
            faces.AddRange(p.ProjectingLeft);
            faces.AddRange(p.ProjectingRight);
            foreach (FaceInfo f in faces)
            {
                if (f == null || f.Origin == null) continue;
                double x = f.Origin.DotProduct(_right);
                if (x < leftX - tol) { leftX = x; leftRef = f.Ref; }
                else if (x > rightX + tol) { rightX = x; rightRef = f.Ref; }
            }

            List<double> xs = new List<double>();
            if (p.LeftCorbel != null) xs.Add(p.LeftCorbel.MinX);
            if (p.RightCorbel != null) xs.Add(p.RightCorbel.MaxX);
            if (p.ProjMinX < double.MaxValue) xs.Add(p.ProjMinX);
            if (p.ProjMaxX > double.MinValue) xs.Add(p.ProjMaxX);
            foreach (EnvBox b in _envelope) { xs.Add(b.X0); xs.Add(b.X1); }
            foreach (double x in xs)
            {
                if (x < leftX - tol) { leftX = x; leftRef = null; }
                else if (x > rightX + tol) { rightX = x; rightRef = null; }
            }

            if (leftX < _leftX - tol)
                pts.Add(new TubeCenter { Axis = 1, X = leftX, Y = _colMidY, RefH = leftRef, NoNative = true, Source = "edge" });
            if (rightX > _rightX + tol)
                pts.Add(new TubeCenter { Axis = 1, X = rightX, Y = _colMidY, RefH = rightRef, NoNative = true, Source = "edge" });
            return pts;
        }

        /// <summary>The same for the top / bottom blocks (a tier): the outermost top and bottom position.</summary>
        private List<TubeCenter> CorbelOuterPointsV()
        {
            List<TubeCenter> pts = new List<TubeCenter>();
            ColumnParts p = _parts;
            if (p == null) return pts;

            double tol = SamePositionFt;
            double top = _topY, bottom = _bottomY;
            Reference topRef = null, bottomRef = null;

            if (p.TopBlockTop != null && p.TopBlockTop.Origin != null)
            {
                double y = p.TopBlockTop.Origin.DotProduct(_up);
                if (y > top + tol) { top = y; topRef = p.TopBlockTop.Ref; }
            }
            if (p.BottomBlockBottom != null && p.BottomBlockBottom.Origin != null)
            {
                double y = p.BottomBlockBottom.Origin.DotProduct(_up);
                if (y < bottom - tol) { bottom = y; bottomRef = p.BottomBlockBottom.Ref; }
            }
            if (p.TopBlock != null && p.TopBlock.MaxY > top + tol) { top = p.TopBlock.MaxY; topRef = null; }
            if (p.BottomBlock != null && p.BottomBlock.MinY < bottom - tol) { bottom = p.BottomBlock.MinY; bottomRef = null; }

            if (top > _topY + tol)
                pts.Add(new TubeCenter { Axis = 2, X = _colMidX, Y = top, RefV = topRef, NoNative = true, Source = "edge" });
            if (bottom < _bottomY - tol)
                pts.Add(new TubeCenter { Axis = 2, X = _colMidX, Y = bottom, RefV = bottomRef, NoNative = true, Source = "edge" });
            return pts;
        }

        /// <summary>
        /// Where a row's dimension line starts and ends. A row that reaches past the part (corbel, ledge, notch ...)
        /// carries its label beyond its last tick, so the label never lands on the last segment's value.
        /// </summary>
        private void RowExtent(List<TubeCenter> pts, out double left, out double right)
        {
            left = _leftX;
            right = _rightX;
            foreach (TubeCenter c in pts)
            {
                if (c.Axis == 2) continue;
                if (c.X < left) left = c.X;
                if (c.X > right) right = c.X;
            }
        }

        // =====================================================================
        //  Circle fallback: circle-looking bars / couplers / tubes that nothing else detected
        // =====================================================================

        /// <summary>
        /// Looks at the geometry of the elements of the view (family instances of any kind, rebar couplers ... - not rebar,
        /// which has its own rule) for full circles that face the view. A circle that no family group or bar group measures
        /// gets a point at its exact centre: a marker line is drawn there and the dimension goes to it, never off centre.
        /// One group per circle size, the biggest first (GC-1, GC-2 ...).
        /// </summary>
        private List<DetectedGroup> CircleFallbackGroups(List<Element> members, Element main, List<DetectedGroup> existing)
        {
            List<DetectedGroup> result = new List<DetectedGroup>();
            if (!CircleFallback) return result;

            try
            {
                Dictionary<long, Element> pool = new Dictionary<long, Element>();
                foreach (Element m in members)
                    if (m != null) pool[m.Id.Value] = m;

                BoundingBoxXYZ bb = main != null ? main.get_BoundingBox(null) : null;
                if (bb != null)
                {
                    XYZ pad = new XYZ(CouplerSearchPadFt, CouplerSearchPadFt, CouplerSearchPadFt);
                    Outline outline = new Outline(bb.Min - pad, bb.Max + pad);
                    foreach (Element e in new FilteredElementCollector(_doc, _view.Id)
                        .WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(outline)))
                        if (e != null && !pool.ContainsKey(e.Id.Value)) pool[e.Id.Value] = e;
                }

                Dictionary<long, DetectedGroup> ownerOf = new Dictionary<long, DetectedGroup>();
                foreach (DetectedGroup g in existing)
                    foreach (FamilyInstance fi in g.Instances) ownerOf[fi.Id.Value] = g;

                List<CircleHit> hits = new List<CircleHit>();
                int scanned = 0, withCircles = 0, covered = 0;
                foreach (Element e in pool.Values)
                {
                    if (scanned >= CircleScanLimit) break;
                    if (e is ElementType || e is Autodesk.Revit.DB.Structure.Rebar || e is CurveElement ||
                        e is Dimension || e is TextElement || e is View) continue;

                    DetectedGroup owner;
                    ownerOf.TryGetValue(e.Id.Value, out owner);
                    if (owner != null && (owner.IsHookMode || owner.Measure == MeasureTo.Edges)) continue;

                    scanned++;
                    List<CircleHit> found = CirclesOf(e);
                    if (found.Count == 0) continue;
                    withCircles++;

                    if (owner != null)
                    {
                        // the family's own group measures the biggest circle facing the view; only a circle it misses is added
                        CircleHit biggest = found.OrderByDescending(h => h.R).First();
                        double cx, cy;
                        string src;
                        FamilyInstance fi = e as FamilyInstance;
                        if (fi != null && TryGetCenter(fi, out cx, out cy, out src) && src == "circle centre" &&
                            Math.Abs(cx - biggest.X) <= CircleCoveredFt && Math.Abs(cy - biggest.Y) <= CircleCoveredFt)
                        {
                            covered++;
                            continue;
                        }
                        found = new List<CircleHit> { biggest };
                    }

                    foreach (CircleHit h in found)
                        if (InsideAssemblyFootprint(h.X, h.Y)) hits.Add(h);
                }

                _diag.AppendLine($"Circle scan: {scanned} element(s) looked at, {withCircles} with circles facing the view, " +
                                 $"{covered} already measured by their family group, {hits.Count} circle(s) left.");

                result = BuildCircleGroups(hits);
            }
            catch (Exception ex) { _diag.AppendLine("Circle scan failed: " + ex.Message); }
            return result;
        }

        /// <summary>True when the point lies inside the part as seen in the view (body, corbels, blocks), within about 9 mm.</summary>
        private bool InsideAssemblyFootprint(double x, double y)
        {
            double tol = ProjectTolFt;
            if (_envelope.Count == 0)
                return x >= _leftX - tol && x <= _rightX + tol && y >= _bottomY - tol && y <= _topY + tol;
            foreach (EnvBox b in _envelope)
                if (x >= b.X0 - tol && x <= b.X1 + tol && y >= b.Y0 - tol && y <= b.Y1 + tol) return true;
            return false;
        }

        /// <summary>Full circles that face the view, from the 3D geometry (Fine detail first, then the view's own geometry).</summary>
        private List<CircleHit> CirclesOf(Element e)
        {
            List<CircleHit> hits = new List<CircleHit>();
            Options[] sets =
            {
                new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false, IncludeNonVisibleObjects = true },
                new Options { View = _view, ComputeReferences = false, IncludeNonVisibleObjects = true }
            };

            foreach (Options opts in sets)
            {
                GeometryElement ge = null;
                try { ge = e.get_Geometry(opts); } catch { }
                if (ge == null) continue;

                Dictionary<string, double[]> acc = new Dictionary<string, double[]>();
                try
                {
                    foreach (GeometryObject o in FlattenGeometry(ge))
                    {
                        Arc a = o as Arc;
                        if (a != null) { AddArc(a, acc); continue; }
                        Solid s = o as Solid;
                        if (s == null || s.Faces.Size == 0) continue;
                        foreach (Edge ed in s.Edges)
                            AddArc(ed.AsCurve() as Arc, acc);
                    }
                }
                catch { }

                foreach (double[] v in acc.Values)
                    if (v[3] >= 0.97 * 2.0 * Math.PI * v[2])        // one full circle, or two half arcs that make one
                        hits.Add(new CircleHit { X = v[0], Y = v[1], R = v[2], Source = e });
                if (hits.Count > 0) break;
            }
            return hits;
        }

        /// <summary>Adds an arc that faces the view to the running total of its circle (key = centre, radius, depth).</summary>
        private void AddArc(Arc a, Dictionary<string, double[]> acc)
        {
            if (a == null || Math.Abs(a.Normal.DotProduct(_dir)) < 0.98) return;
            double rMm = a.Radius * 304.8;
            if (rMm < CircleMinRadiusMm || rMm > CircleMaxRadiusMm) return;

            double x = a.Center.DotProduct(_right), y = a.Center.DotProduct(_up), d = a.Center.DotProduct(_dir);
            string key = Math.Round(x * 304.8 * 2.0) + "|" + Math.Round(y * 304.8 * 2.0) + "|" + Math.Round(rMm * 2.0) + "|" + Math.Round(d * 304.8);
            double[] v;
            if (!acc.TryGetValue(key, out v)) { v = new[] { x, y, a.Radius, 0.0 }; acc[key] = v; }
            v[3] += a.Length;
        }

        /// <summary>One group per circle size (biggest first). Coaxial circles (a coupler and its bore) count once, as the bigger one.</summary>
        private List<DetectedGroup> BuildCircleGroups(List<CircleHit> hits)
        {
            List<DetectedGroup> groups = new List<DetectedGroup>();

            List<CircleHit> kept = new List<CircleHit>();
            foreach (CircleHit h in hits.OrderByDescending(h => h.R))
                if (!kept.Any(k => Math.Abs(k.X - h.X) <= CircleSameCentreFt && Math.Abs(k.Y - h.Y) <= CircleSameCentreFt))
                    kept.Add(h);

            int no = 0;
            foreach (IGrouping<double, CircleHit> cls in kept.GroupBy(h => Math.Round(h.R * 304.8)).OrderByDescending(c => c.Key))
            {
                no++;
                List<CircleHit> items = cls.ToList();
                bool coupler = items.Any(h => LooksLikeCoupler(h.Source));
                List<string> names = items.Where(h => h.Source != null).Select(h => SourceName(h.Source))
                                          .Where(n => n.Length > 0).Distinct().Take(2).ToList();

                DetectedGroup g = new DetectedGroup
                {
                    Key = "CIRC|" + (cls.Key * 2.0).ToString("0"),
                    Kind = GroupKind.Embed,
                    Precomputed = true,
                    IsCircleFallback = true,
                    IsCoupler = coupler,
                    Count = items.Count,
                    SortRank = 2,
                    SortNumber = 1000 + no,
                    Measure = MeasureTo.Centre,
                    Label = (coupler ? "GC-" : "CIRCLE-") + no,
                    Title = $"Circles d{cls.Key * 2.0:0} mm x{items.Count}" + (names.Count > 0 ? "  [" + string.Join(", ", names) + "]" : "") +
                            "  - marker on each centre"
                };
                foreach (CircleHit h in items)
                    g.Points.Add(new TubeCenter { X = h.X, Y = h.Y, Source = "circle centre (marker)", NoNative = true });
                groups.Add(g);
            }
            return groups;
        }

        private static bool LooksLikeCoupler(Element e)
        {
            if (e == null) return false;
            try
            {
                FamilyInstance fi = e as FamilyInstance;
                if (fi != null && fi.Symbol != null && CouplerRegex.IsMatch((fi.Symbol.FamilyName ?? "") + " " + (fi.Symbol.Name ?? ""))) return true;
                return e.Category != null && e.Category.Name != null && e.Category.Name.IndexOf("coupler", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static string SourceName(Element e)
        {
            try
            {
                FamilyInstance fi = e as FamilyInstance;
                if (fi != null && fi.Symbol != null) return (fi.Symbol.FamilyName ?? "").Trim();
                return e.Category != null ? (e.Category.Name ?? "").Trim() : "";
            }
            catch { return ""; }
        }

        /// <summary>Centre dimension (left | centre | right), optionally also vertical (top | centre | bottom).</summary>
        private void PlaceCentreSection(ColumnDimChoice choice)
        {
            double ceRowY = RowYAt(_hIdx);
            double ceTierX = TierXAt(_vIdx);
            bool ceH = false, ceV = false;

            if (choice.CentreLength)
            {
                ceH = Place("Centre length", () =>
                {
                    Line probeLine = Line.CreateBound(P(_leftX, ceRowY), P(_rightX, ceRowY));
                    string how;
                    Reference centreRef = GetColumnCentreRef(_column, _fLeft, _fRight, probeLine, _colMidX, _colMidY, out how);
                    if (centreRef == null) { _lastReason = "no centre reference available"; return false; }
                    _diag.AppendLine($"Centre length uses the {how}.");
                    return PlaceHorizontal("Centre length", new[] { _fLeft.Ref, _fRight.Ref }, new[] { centreRef },
                        ceRowY, _leftX, _rightX, _rightX, choice.CentreLabel, 1);
                });
                if (ceH) _hIdx++;
            }

            if (choice.CentreVertical)
            {
                ceV = Place("Centre width", () =>
                {
                    List<Reference> cands = MakeMarkerRefs(
                        new List<TubeCenter> { new TubeCenter { X = _colMidX, Y = _colMidY } }, false);
                    return PlaceVertical("Centre width", new[] { _fTop.Ref, _fBottom.Ref }, cands,
                        ceTierX, _bottomY, _topY, null, 1);
                });
                if (ceV) _vIdx++;
            }

            if (DrawLinkLines && ceH && ceV)
                Place("Centre link lines", () => { DrawLink(ceTierX, _topY, ceRowY, _leftX); return true; });
        }

        // =====================================================================
        //  ELEVATION VIEWS (back / front / right / left)
        // =====================================================================

        /// <summary>
        /// Horizontal rows go above the highest part; EVERY vertical tier goes to the left of it.
        /// Rows (nearest first): CORBEL, centre, the ticked groups, overall length.
        /// Left tiers (nearest first): the tiers that are linked to a row, in the order of their rows (tier 1 corbel /
        /// head / top-hook levels, tier 2 hook levels, the heights of the ticked groups), then the groups that have no
        /// row, then tier 3 overall height (+ dowel) and tier 4 height including dowel.
        /// </summary>
        private Result RunElevation(ColumnDimChoice choice, List<DetectedGroup> groups, List<Element> members)
        {
            List<DetectedGroup> chosen = groups.Where(g => g.WantH || g.WantV).ToList();
            _corbelGroupH = chosen.Any(g => g.IsCorbel && g.WantH);
            _corbelGroupV = chosen.Any(g => g.IsCorbel && g.WantV);
            _diag.AppendLine($"Elevation view: body {(_rightX - _leftX) * 304.8:0} wide x {(_topY - _bottomY) * 304.8:0} high.");

            bool needTiers = choice.Tier1 || choice.Tier2 || choice.Tier3 || choice.Tier4;
            bool needMarkers = chosen.Count > 0 || choice.CentreLength || choice.Corbel;

            using (Transaction t = new Transaction(_doc, "Smart Dimensioning - elevation"))
            {
                t.Start();

                if (needMarkers)
                    ChooseMarkerStyle(_fLeft, _fRight, _leftX, _rightX, _topY, _colMidX, _colMidY);

                // ---- Embeds that define the vertical tiers (corbels, hooks, dowel)
                List<Reference> topHookRef = new List<Reference>();
                List<Reference> lowerHookRefs = new List<Reference>();
                List<Reference> corbelRefs = new List<Reference>();
                Reference extremeBottomDowel = null;
                if (needTiers)
                    HarvestBackViewEmbeds(members, _column, _bottomY, _topY, _fBottom.Ref, _fTop.Ref,
                        out topHookRef, out lowerHookRefs, out corbelRefs, out extremeBottomDowel);

                _hIdx = 0;
                double firstRowY = double.NaN, firstRowEndX = _leftX, hooksRowY = double.NaN;

                // ---------------- CORBEL row: always the OUTER geometry of the corbels (face, or a marker at the exact position)
                if (choice.Corbel)
                {
                    List<TubeCenter> outer = CorbelOuterPoints();
                    if (_corbelGroupH)
                    {
                        _diag.AppendLine("CORBEL option not drawn twice: the ticked corbel family row already dimensions the outer faces.");
                    }
                    else if (outer.Count == 0)
                    {
                        _diag.AppendLine("CORBEL skipped: no projecting corbels were found on the " + PartName + ".");
                        _skipped.Add("CORBEL - no projecting corbels were found");
                    }
                    else
                    {
                        double ry = RowYAt(_hIdx);
                        bool ok = Place("Corbel row", () =>
                            PlaceHorizontal("Corbel row", new[] { _fLeft.Ref, _fRight.Ref }, MakeMarkerRefs(outer, true), ry,
                                _rowsLeftX, _rowsRightX, _rowsRightX, choice.CorbelLabel, 1));
                        if (ok)
                        {
                            _hIdx++;
                            if (double.IsNaN(firstRowY)) { firstRowY = ry; firstRowEndX = _rowsLeftX; }
                        }
                    }
                }

                // ---------------- Centre dimension (left | centre | right)
                if (choice.CentreLength)
                {
                    double ry = RowYAt(_hIdx);
                    bool ok = Place("Centre length", () =>
                    {
                        Line probeLine = Line.CreateBound(P(_leftX, ry), P(_rightX, ry));
                        string how;
                        Reference centreRef = GetColumnCentreRef(_column, _fLeft, _fRight, probeLine, _colMidX, _colMidY, out how);
                        if (centreRef == null) { _lastReason = "no centre reference available"; return false; }
                        _diag.AppendLine($"Centre length uses the {how}.");
                        return PlaceHorizontal("Centre length", new[] { _fLeft.Ref, _fRight.Ref }, new[] { centreRef },
                            ry, _leftX, _rightX, _rightX, choice.CentreLabel, 1);
                    });
                    if (ok)
                    {
                        _hIdx++;
                        if (double.IsNaN(firstRowY)) { firstRowY = ry; firstRowEndX = _leftX; }
                    }
                }

                // ---------------- Detected groups: one row each (e.g. lifting hooks 155 | 440 | 155)
                Dictionary<DetectedGroup, double> groupRowY = new Dictionary<DetectedGroup, double>();
                foreach (DetectedGroup g in chosen)
                {
                    if (!g.WantH) continue;
                    if (g.Points.Count == 0)
                    {
                        _diag.AppendLine($"{g.Title} row skipped: no positions were found in this view.");
                        _skipped.Add(g.Title + " horizontal - no positions found in this view");
                        continue;
                    }

                    double ry = RowYAt(_hIdx);
                    string name = g.Title + " horizontal";
                    List<TubeCenter> pts = g.Points;
                    double rowL, rowR;
                    RowExtent(pts, out rowL, out rowR);
                    bool ok = Place(name, () =>
                        PlaceHorizontal(name, new[] { _fLeft.Ref, _fRight.Ref }, MakeMarkerRefs(HPos(pts), true),
                            ry, rowL, rowR, rowR, g.Label, 1));
                    if (!ok) continue;

                    _hIdx++;
                    groupRowY[g] = ry;
                    if (g.Kind == GroupKind.Hook && double.IsNaN(hooksRowY)) hooksRowY = ry;
                    if (double.IsNaN(firstRowY)) { firstRowY = ry; firstRowEndX = _leftX; }
                }

                // ---------------- Overall length (outermost row)
                if (choice.OverallLength)
                {
                    double ry = RowYAt(_hIdx);
                    Place("Overall length", () =>
                        PlaceHorizontal("Overall length", new[] { _fLeft.Ref, _fRight.Ref }, new Reference[0],
                            ry, _leftX, _rightX, _rightX, choice.LengthLabel, 0));
                }

                // ---------------- Vertical tiers: ALL on the left of the part, nearest first.
                // A tier sits in the same order as the row it is linked to, so the L-shaped link lines never cross.
                List<TierJob> jobs = new List<TierJob>();

                if (choice.Tier1)
                    jobs.Add(new TierJob
                    {
                        Name = "Tier 1",
                        Seq = 0,
                        RowY = firstRowY,
                        LinkStartY = _topY,
                        LinkEndX = firstRowEndX,
                        Draw = x =>
                        {
                            List<Reference> cands = new List<Reference>();
                            if (!_corbelGroupV) cands.AddRange(corbelRefs);   // a ticked corbel family tier already measures the corbel's outer levels
                            cands.AddRange(topHookRef);
                            return PlaceVertical("Tier 1", new[] { _fBottom.Ref, _fTop.Ref }, cands, x, _bottomY, _topY, null, 1);
                        }
                    });

                if (choice.Tier2)
                    jobs.Add(new TierJob
                    {
                        Name = "Tier 2",
                        Seq = 1,
                        RowY = hooksRowY,
                        LinkStartY = _topY,
                        LinkEndX = _leftX,
                        Draw = x => PlaceVertical("Tier 2", new[] { _fBottom.Ref, _fTop.Ref }, lowerHookRefs, x, _bottomY, _topY,
                            choice.Tier2Label, 1)
                    });

                // heights of the ticked groups: bottom face -> each level. A group that has its own row is linked to
                // it (and labelled there); a group without a row carries its label on the tier.
                HashSet<string> picLevelKeys = new HashSet<string>();
                HashSet<string> levelTiersDone = new HashSet<string>();
                foreach (DetectedGroup g in chosen)
                {
                    if (!g.WantV) continue;
                    if (g.Points.Count == 0)
                    {
                        _diag.AppendLine($"{g.Title} height skipped: no positions were found in this view.");
                        _skipped.Add(g.Title + " vertical - no positions found in this view");
                        continue;
                    }

                    // the levels of one tube type (CMS 2 ...) share ONE height tier, drawn from the first ticked level
                    List<TubeCenter> tierPoints = g.Points;
                    if (!string.IsNullOrEmpty(g.LevelKey))
                    {
                        if (!levelTiersDone.Add(g.LevelKey))
                        {
                            _diag.AppendLine($"{g.Title} vertical: its level is part of the height tier of the first {g.Label} level.");
                            continue;
                        }
                        DetectedGroup levelGroup = g;
                        tierPoints = chosen.Where(c => c.WantV && c.LevelKey == levelGroup.LevelKey)
                                           .SelectMany(c => c.Points).ToList();
                    }

                    List<TubeCenter> levels = VPos(tierPoints);
                    if (levels.Count == 0)
                    {
                        _diag.AppendLine($"{g.Title} height skipped: it has no levels, only positions along the length.");
                        _skipped.Add(g.Title + " vertical - no levels found");
                        continue;
                    }
                    bool isFeat = g.Kind == GroupKind.Feature || g.Measure == MeasureTo.EndPlane;   // top face | levels | bottom face
                    if (g.Measure == MeasureTo.EndPlane)
                    {
                        string lk = string.Join("|", levels.Select(c => Math.Round(c.Y * 304.8).ToString("0")));
                        if (!picLevelKeys.Add(lk))
                        {
                            _diag.AppendLine($"{g.Title} vertical: same heights as an earlier PIC row - drawn once.");
                            continue;
                        }
                    }
                    double lineTop = isFeat ? _topY : levels.Max(c => c.Y);
                    double ownRowY;
                    bool hasRow = groupRowY.TryGetValue(g, out ownRowY);
                    string tierName = g.Title + " vertical";
                    string tierLabel = hasRow ? null : g.Label;
                    jobs.Add(new TierJob
                    {
                        Name = tierName,
                        Seq = 10 + jobs.Count,
                        RowY = hasRow ? ownRowY : double.NaN,
                        LinkStartY = lineTop,
                        LinkEndX = _leftX,
                        Draw = x => PlaceVertical(tierName,
                            isFeat ? new[] { _fBottom.Ref, _fTop.Ref } : new[] { _fBottom.Ref },
                            MakeMarkerRefs(levels, false), x, _bottomY, lineTop, tierLabel, 1)
                    });
                }

                if (choice.Tier3)
                    jobs.Add(new TierJob
                    {
                        Name = "Tier 3",
                        Seq = 100,
                        Draw = x =>
                        {
                            List<Reference> cands = new List<Reference>();
                            if (extremeBottomDowel != null) cands.Add(extremeBottomDowel);
                            return PlaceVertical("Tier 3", new[] { _fBottom.Ref, _fTop.Ref }, cands, x, _bottomY, _topY,
                                choice.Tier3Label, 0);
                        }
                    });

                if (choice.Tier4)
                {
                    if (extremeBottomDowel == null)
                    {
                        _diag.AppendLine("Tier 4 skipped: no dowel / receptor found below the bottom of the " + PartName + ".");
                        _skipped.Add("Tier 4 - no dowel / receptor found below the bottom of the " + PartName);
                    }
                    else
                    {
                        jobs.Add(new TierJob
                        {
                            Name = "Tier 4",
                            Seq = 101,
                            Draw = x => PlaceVertical("Tier 4", new[] { _fTop.Ref }, new[] { extremeBottomDowel }, x,
                                _bottomY, _topY, null, 1)
                        });
                    }
                }

                List<TierJob> ordered = jobs
                    .OrderBy(j => double.IsNaN(j.RowY) ? 1 : 0)
                    .ThenBy(j => double.IsNaN(j.RowY) ? 0.0 : j.RowY)
                    .ThenBy(j => j.Seq)
                    .ToList();

                int vIdx = 0;
                List<double> linkedRows = new List<double>();
                foreach (TierJob job in ordered)
                {
                    double tierX = TierXAt(vIdx);
                    if (!Place(job.Name, () => job.Draw(tierX))) continue;
                    vIdx++;

                    if (DrawLinkLines && !double.IsNaN(job.RowY) && !linkedRows.Any(r => Math.Abs(r - job.RowY) < 1e-6))
                    {
                        linkedRows.Add(job.RowY);
                        Place(job.Name + " link lines", () => { DrawLink(tierX, job.LinkStartY, job.RowY, job.LinkEndX); return true; });
                    }
                }

                ConcealMarkers();

                t.Commit();
            }

            FinishReport();
            return Result.Succeeded;
        }

        // =====================================================================
        //  REPORT
        // =====================================================================

        private void FinishReport()
        {
            List<string> removed = _created.Where(c => !c.Item1.IsValidObject).Select(c => c.Item2).ToList();
            foreach (string r in removed)
            {
                _placed.Remove(r);
                _skipped.Add(r + " - removed by Revit when the transaction committed (its references became invalid)");
            }
            ShowReport();
        }

        private void ShowReport()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"View: {_view.Name}  ({(_elevationRun ? "elevation" : "section / plan")}, scale 1:{_scale:0})");
            sb.AppendLine($"Dimension strings placed: {_placed.Count}");
            foreach (string p in _placed) sb.AppendLine("   + " + p);

            if (_skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Not placed ({_skipped.Count}):");
                foreach (string s in _skipped) sb.AppendLine("   - " + s);
            }

            if (!string.IsNullOrEmpty(_warnings))
            {
                sb.AppendLine();
                sb.AppendLine("Warnings:");
                sb.Append(_warnings);
            }

            TaskDialog td = new TaskDialog("Smart Dimensioning");
            td.MainInstruction = _placed.Count == 0 ? "Nothing was placed"
                : _skipped.Count == 0 ? "Dimensions placed"
                : "Dimensions placed - some could not be";
            td.MainContent = sb.ToString();
            if (ShowDiagnostics && _diag.Length > 0) td.ExpandedContent = _diag.ToString();
            td.Show();
        }

        // ---- trial-dimension overloads that take a point instead of a line (used by the elevation harvesting)

        private bool TryDimensionSegments(ReferenceArray refs, XYZ origin, out List<double> segs)
        {
            return TryDimensionSegments(refs, Line.CreateBound(origin, origin + _up), out segs);
        }

        private bool TestDimension(ReferenceArray refs, XYZ origin)
        {
            return TestDimension(refs, Line.CreateBound(origin, origin + _up));
        }

        /// <summary>Drops the highest hook(s): the top hook sits on the centre line and is not part of the side-hook rows.</summary>
        private static List<TubeCenter> DropTopHooks(List<TubeCenter> hooks)
        {
            if (hooks.Count < 2) return hooks;
            double maxZ = hooks.Max(h => h.Z);
            List<TubeCenter> lower = hooks.Where(h => maxZ - h.Z > 0.2).ToList();   // more than ~60 mm below the highest
            return lower.Count > 0 ? lower : hooks;
        }

        private static double HookWorldZ(FamilyInstance fi)
        {
            BoundingBoxXYZ bb = fi.get_BoundingBox(null);
            if (bb == null) return 0;
            Transform tf = bb.Transform ?? Transform.Identity;
            return tf.OfPoint((bb.Min + bb.Max) / 2.0).Z;
        }

        // =====================================================================
        //  Elevation helpers (ported from the elevation tool)
        // =====================================================================

        /// <summary>If the reference lies below the column bottom, returns how far (feet); otherwise 0.</summary>
        private double BelowBottomDistance(Reference r, Reference bottomFace, Reference topFace, double colHeightFt)
        {
            ReferenceArray arr = new ReferenceArray();
            arr.Append(r);
            arr.Append(bottomFace);
            arr.Append(topFace);
            List<double> segs;
            if (!TryDimensionSegments(arr, _testOrigin, out segs) || segs.Count != 2) return 0;
            // Revit orders segments bottom-to-top: [r -> bottom, bottom -> top]
            if (Math.Abs(segs[1] - colHeightFt) < 0.01 && segs[0] >= MinSegmentFt) return segs[0];
            return 0;
        }


        private bool IsUsable(Reference candidate, Reference bottomFace, Reference topFace)
        {
            ReferenceArray arr = new ReferenceArray();
            arr.Append(bottomFace);
            arr.Append(topFace);
            arr.Append(candidate);
            return TestDimension(arr, _testOrigin);
        }


        private static IEnumerable<Solid> GetSolids(GeometryElement ge)
        {
            foreach (GeometryObject o in FlattenGeometry(ge))
                if (o is Solid s && s.Faces.Size > 0) yield return s;
        }

        private static IEnumerable<PlanarFace> GetHorizontalFaces(GeometryElement ge, XYZ viewUp, double minDot = 0.99)
        {
            foreach (Solid s in GetSolids(ge))
                foreach (Face f in s.Faces)
                    if (f is PlanarFace pf && pf.Reference != null &&
                        Math.Abs(pf.FaceNormal.DotProduct(viewUp)) > minDot)
                        yield return pf;
        }


        /// <summary>Min/max of an element's bounding box projected on an axis (all 8 corners, so rotated views are fine).</summary>
        private bool TryGetExtents(Element e, XYZ axis, out double min, out double max)
        {
            min = double.MaxValue; max = double.MinValue;
            BoundingBoxXYZ bb = e.get_BoundingBox(_view) ?? e.get_BoundingBox(null);
            if (bb == null) return false;
            Transform tf = bb.Transform ?? Transform.Identity;

            double[] xs = { bb.Min.X, bb.Max.X };
            double[] ys = { bb.Min.Y, bb.Max.Y };
            double[] zs = { bb.Min.Z, bb.Max.Z };
            foreach (double x in xs)
                foreach (double y in ys)
                    foreach (double z in zs)
                    {
                        double d = tf.OfPoint(new XYZ(x, y, z)).DotProduct(axis);
                        if (d < min) min = d;
                        if (d > max) max = d;
                    }
            return true;
        }

        /// <summary>Highest point of anything in the assembly (bars, hooks, dowels), along the view's up axis.</summary>
        private double ComputeAssemblyTopZ(List<Element> elems, XYZ viewUp, double colTopZ)
        {
            double top = colTopZ;
            foreach (Element e in elems)
            {
                double mn, mx;
                if (TryGetExtents(e, viewUp, out mn, out mx) && mx > top) top = mx;
            }
            return top;
        }


        private static void TrackLowestDowel(GeometryElement ge, XYZ viewUp, double colBottomZ,
            ref double lowestZ, ref Reference lowestRef)
        {
            foreach (PlanarFace pf in GetHorizontalFaces(ge, viewUp))
            {
                double z = pf.Origin.DotProduct(viewUp);
                if (z < lowestZ && z < (colBottomZ - GeomTolFt))
                {
                    lowestZ = z;
                    lowestRef = pf.Reference;
                }
            }
        }

        /// <summary>Highest and lowest horizontal face of a corbel, each paired with its exact Z.</summary>
        private static void CollectCorbelFaceRefs(FamilyInstance inst, XYZ viewUp, Options opts,
            List<Tuple<Reference, double>> sink)
        {
            GeometryElement ge = inst.get_Geometry(opts);
            if (ge == null) return;

            Reference top = null, bottom = null;
            double maxZ = double.MinValue, minZ = double.MaxValue;

            foreach (PlanarFace pf in GetHorizontalFaces(ge, viewUp))
            {
                double z = pf.Origin.DotProduct(viewUp);
                if (z > maxZ) { maxZ = z; top = pf.Reference; }
                if (z < minZ) { minZ = z; bottom = pf.Reference; }
            }

            if (top != null) sink.Add(Tuple.Create(top, maxZ));
            if (bottom != null && Math.Abs(maxZ - minZ) > GeomTolFt) sink.Add(Tuple.Create(bottom, minZ));
        }

        /// <summary>Family reference planes (DimRef / Top / Bottom) with Z estimated from the bounding box.</summary>
        private static void CollectCorbelPlaneRefs(FamilyInstance inst, double zMin, double zMax,
            List<Tuple<Reference, double>> sink)
        {
            try
            {
                Reference named = inst.GetReferenceByName("DimRef");
                if (named != null) sink.Add(Tuple.Create(named, zMax));
            }
            catch { }

            try
            {
                IList<Reference> tops = inst.GetReferences(FamilyInstanceReferenceType.Top);
                if (tops != null && tops.Count > 0) sink.Add(Tuple.Create(tops[0], zMax));
            }
            catch { }

            try
            {
                IList<Reference> bottoms = inst.GetReferences(FamilyInstanceReferenceType.Bottom);
                if (bottoms != null && bottoms.Count > 0) sink.Add(Tuple.Create(bottoms[0], zMin));
            }
            catch { }
        }

        /// <summary>
        /// Downward-facing horizontal faces of the column body between its top and bottom that reach the
        /// column's side extremes (the underside of a head block, for example). Each is tested against Revit.
        /// </summary>
        private void CollectColumnStepFaces(Element column, double colTopZ, double colBottomZ,
            Reference bottomFace, Reference topFace, List<Tuple<Reference, double>> sink)
        {
            Options opts = new Options { ComputeReferences = true, View = _view };
            GeometryElement ge = column.get_Geometry(opts);
            if (ge == null) return;

            XYZ up = _view.UpDirection, right = _view.RightDirection;

            foreach (Solid s in GetSolids(ge))
            {
                foreach (Face f in s.Faces)
                {
                    if (!(f is PlanarFace pf) || pf.Reference == null) continue;
                    if (pf.FaceNormal.DotProduct(up) > -0.99) continue;   // underside faces only

                    double z = pf.Origin.DotProduct(up);
                    if (z <= colBottomZ + GeomTolFt || z >= colTopZ - GeomTolFt) continue;

                    // must reach the left or right extreme of the column silhouette
                    double mn = double.MaxValue, mx = double.MinValue;
                    foreach (CurveLoop loop in pf.GetEdgesAsCurveLoops())
                        foreach (Curve c in loop)
                            foreach (XYZ p in c.Tessellate())
                            {
                                double d = p.DotProduct(right);
                                if (d < mn) mn = d;
                                if (d > mx) mx = d;
                            }
                    if (mn > _colLeftX + ProtrusionTolFt && mx < _colRightX - ProtrusionTolFt) continue;

                    if (IsUsable(pf.Reference, bottomFace, topFace))
                        sink.Add(Tuple.Create(pf.Reference, z));
                }
            }
        }

        private static Reference FindHookGeometryRef(GeometryElement ge, XYZ viewUp)
        {
            foreach (GeometryObject o in FlattenGeometry(ge))
            {
                if (o is Solid solid)
                {
                    foreach (Face face in solid.Faces)
                        if (face is PlanarFace pf && pf.Reference != null &&
                            Math.Abs(pf.FaceNormal.DotProduct(viewUp)) > 0.99)
                            return pf.Reference;
                }
                else if (o is Line line && line.Reference != null &&
                         Math.Abs(line.Direction.DotProduct(viewUp)) < 0.05)
                {
                    return line.Reference;
                }
            }
            return null;
        }

        // =====================================================================
        //  Elevation harvesting (corbels, hooks, dowels)
        // =====================================================================

        private void HarvestBackViewEmbeds(List<Element> elementsToProcess, Element mainColumn, double colBottomZ, double colTopZ,
            Reference bottomFace, Reference topFace,
            out List<Reference> topHookRef, out List<Reference> lowerHookRefs, out List<Reference> corbelRefs,
            out Reference extremeBottomDowel)
        {
            topHookRef = new List<Reference>();
            lowerHookRefs = new List<Reference>();
            corbelRefs = new List<Reference>();
            extremeBottomDowel = null;
            double absoluteLowestDowelZ = double.MaxValue;

            List<Tuple<Reference, double>> tempHooks = new List<Tuple<Reference, double>>();
            List<Tuple<Reference, double>> tempCorbels = new List<Tuple<Reference, double>>();

            XYZ viewUp = _view.UpDirection;
            XYZ viewRight = _view.RightDirection;
            Options geomOptions = new Options { ComputeReferences = true, View = _view, IncludeNonVisibleObjects = true };

            // family name -> role, for the diagnostics report
            Dictionary<string, string> roles = new Dictionary<string, string>();
            int rebarCount = 0, corbelCount = 0, hookCount = 0, dowelCount = 0;
            double dowelLowestMm = double.MaxValue;
            List<FamilyInstance> dowelInsts = new List<FamilyInstance>();
            int dowelHorizFaces = 0, dowelHorizRefs = 0;

            foreach (Element elem in elementsToProcess)
            {
                if (elem is FamilyInstance inst)
                {
                    if (inst.Category != null && inst.Category.Id.Value == (long)BuiltInCategory.OST_StructuralColumns)
                        continue;

                    string famName = inst.Symbol.FamilyName.ToLower();

                    bool isDowel = famName.Contains("groutec") || famName.Contains("receptor") || famName.Contains("donor") || famName.Contains("tube");
                    bool isHook = HookRegex.IsMatch(famName) || _hookSymbolIds.Contains(inst.Symbol.Id.Value);
                    bool nameCorbel = (famName.Contains("corbel") || famName.Contains("conn") || famName.Contains("pic")) && !isDowel;

                    // Geometry-based corbel detection: anything that sticks out past the column sides
                    bool protrudes = false;
                    if (DetectCorbelsByProtrusion && !isDowel && !isHook)
                    {
                        double rMin, rMax;
                        if (TryGetExtents(inst, viewRight, out rMin, out rMax))
                            protrudes = rMin < _colLeftX - ProtrusionTolFt || rMax > _colRightX + ProtrusionTolFt;
                    }
                    bool isCorbel = (nameCorbel || protrudes) && !isDowel && !isHook;

                    string role = isCorbel ? (nameCorbel ? "corbel (by name)" : "corbel (by protrusion)")
                                : isHook ? "hook" : isDowel ? "dowel" : "ignored";
                    roles[inst.Symbol.FamilyName] = role;

                    GeometryElement geomElem = inst.get_Geometry(geomOptions);

                    if (isCorbel)
                    {
                        corbelCount++;

                        // 1) exact top/bottom faces from the geometry, each tested against Revit
                        List<Tuple<Reference, double>> faceCands = new List<Tuple<Reference, double>>();
                        CollectCorbelFaceRefs(inst, viewUp, geomOptions, faceCands);
                        List<Tuple<Reference, double>> usable = faceCands.Where(c => IsUsable(c.Item1, bottomFace, topFace)).ToList();
                        string source = "geometry faces";

                        // 2) fall back to the family's reference planes
                        int planeCandCount = 0;
                        if (usable.Count == 0)
                        {
                            List<Tuple<Reference, double>> planeCands = new List<Tuple<Reference, double>>();
                            double zMin, zMax;
                            if (TryGetExtents(inst, viewUp, out zMin, out zMax))
                                CollectCorbelPlaneRefs(inst, zMin, zMax, planeCands);
                            planeCandCount = planeCands.Count;
                            usable = planeCands.Where(c => IsUsable(c.Item1, bottomFace, topFace)).ToList();
                            source = "reference planes";
                        }

                        tempCorbels.AddRange(usable);
                        _diag.AppendLine($"Corbel '{inst.Symbol.FamilyName}' ({role}): " +
                                         $"{faceCands.Count} face ref(s) found, " +
                                         (planeCandCount > 0 || source == "reference planes" ? $"{planeCandCount} plane ref(s) found, " : "") +
                                         $"{usable.Count} usable via {source}.");
                    }

                    if (isHook)
                    {
                        hookCount++;
                        Reference validRef = null;

                        // 1. Named reference plane "DimRef"
                        try { validRef = inst.GetReferenceByName("DimRef"); } catch { }

                        // 2. Built-in reference planes
                        if (validRef == null)
                        {
                            FamilyInstanceReferenceType[] refTypes = {
                                FamilyInstanceReferenceType.CenterElevation,
                                FamilyInstanceReferenceType.CenterLeftRight,
                                FamilyInstanceReferenceType.CenterFrontBack,
                                FamilyInstanceReferenceType.Top,
                                FamilyInstanceReferenceType.Bottom
                            };
                            foreach (var rt in refTypes)
                            {
                                IList<Reference> refs = inst.GetReferences(rt);
                                if (refs != null && refs.Count > 0) { validRef = refs[0]; break; }
                            }
                        }

                        // 3. Geometry fallback (horizontal face or the invisible model line)
                        if (validRef == null && geomElem != null)
                            validRef = FindHookGeometryRef(geomElem, viewUp);

                        BoundingBoxXYZ bbox = inst.get_BoundingBox(_view) ?? inst.get_BoundingBox(null);
                        if (bbox != null && validRef != null)
                        {
                            double refZ = ((bbox.Max + bbox.Min) / 2.0).DotProduct(viewUp);
                            tempHooks.Add(new Tuple<Reference, double>(validRef, refZ));
                        }
                    }
                    else if (isDowel && geomElem != null)
                    {
                        dowelCount++;
                        dowelInsts.Add(inst);
                        TrackLowestDowel(geomElem, viewUp, colBottomZ, ref absoluteLowestDowelZ, ref extremeBottomDowel);

                        // probe: where is this dowel relative to the column bottom, and does it expose usable faces?
                        double dmn, dmx;
                        if (TryGetExtents(inst, viewUp, out dmn, out dmx))
                            dowelLowestMm = Math.Min(dowelLowestMm, (dmn - colBottomZ) * 304.8);
                        foreach (Solid ds in GetSolids(geomElem))
                            foreach (Face df in ds.Faces)
                                if (df is PlanarFace dpf && Math.Abs(dpf.FaceNormal.DotProduct(viewUp)) > 0.99)
                                {
                                    dowelHorizFaces++;
                                    if (dpf.Reference != null) dowelHorizRefs++;
                                }
                    }
                }
                else if (elem is Autodesk.Revit.DB.Structure.Rebar rebar)
                {
                    rebarCount++;
                    // Dowels modeled as structural rebar
                    GeometryElement geomElem = rebar.get_Geometry(geomOptions);
                    if (geomElem != null)
                        TrackLowestDowel(geomElem, viewUp, colBottomZ, ref absoluteLowestDowelZ, ref extremeBottomDowel);
                }
            }

            // ---- Fallback 0: dowel family reference planes (DimRef / Bottom). Only accepted if truly BELOW the column bottom.
            if (extremeBottomDowel == null && dowelInsts.Count > 0)
            {
                double best = 0, colH = colTopZ - colBottomZ;
                foreach (FamilyInstance di in dowelInsts)
                {
                    List<Reference> planeRefs = new List<Reference>();
                    try { Reference nm0 = di.GetReferenceByName("DimRef"); if (nm0 != null) planeRefs.Add(nm0); } catch { }
                    try
                    {
                        IList<Reference> bt = di.GetReferences(FamilyInstanceReferenceType.Bottom);
                        if (bt != null && bt.Count > 0) planeRefs.Add(bt[0]);
                    }
                    catch { }

                    foreach (Reference pr in planeRefs)
                    {
                        double dist = BelowBottomDistance(pr, bottomFace, topFace, colH);
                        if (dist > best) { best = dist; extremeBottomDowel = pr; }
                    }
                }
                _diag.AppendLine(extremeBottomDowel != null
                    ? $"Dowel reference plane found {best * 304.8:0.#} mm below the column bottom."
                    : "No dowel DimRef/Bottom plane lies below the column bottom (dowels appear flush with it).");
            }

            // ---- Fallback 1: dowel tips by name found nothing -> use ANY member that sticks out below the column bottom
            if (extremeBottomDowel == null)
            {
                int shown = 0, belowCount = 0;
                foreach (Element e in elementsToProcess)
                {
                    if (e is FamilyInstance fc && fc.Category != null &&
                        fc.Category.Id.Value == (long)BuiltInCategory.OST_StructuralColumns) continue;

                    double mn, mx;
                    if (!TryGetExtents(e, viewUp, out mn, out mx)) continue;
                    if (mn >= colBottomZ - GeomTolFt) continue;

                    belowCount++;
                    if (shown < 5)
                    {
                        string nm = e is FamilyInstance fi2 ? fi2.Symbol.FamilyName : e.GetType().Name;
                        _diag.AppendLine($"Member below column bottom: {nm} ({(colBottomZ - mn) * 304.8:0.#} mm below).");
                        shown++;
                    }

                    GeometryElement g = e.get_Geometry(geomOptions);
                    if (g != null)
                        TrackLowestDowel(g, viewUp, colBottomZ, ref absoluteLowestDowelZ, ref extremeBottomDowel);

                    // family reference-plane fallback (Bottom plane), tested against Revit
                    if (extremeBottomDowel == null && e is FamilyInstance fi3)
                    {
                        try
                        {
                            IList<Reference> bots = fi3.GetReferences(FamilyInstanceReferenceType.Bottom);
                            if (bots != null && bots.Count > 0 && mn < absoluteLowestDowelZ &&
                                IsUsable(bots[0], bottomFace, topFace))
                            {
                                absoluteLowestDowelZ = mn;
                                extremeBottomDowel = bots[0];
                            }
                        }
                        catch { }
                    }
                }
                _diag.AppendLine($"Fallback dowel search: {belowCount} member(s) extend below the column bottom -> " +
                                 (extremeBottomDowel != null ? "reference found." : "no usable reference."));
            }

            // ---- Underside steps of the column itself (e.g. the head block's underside)
            int stepCount0 = tempCorbels.Count;
            try { CollectColumnStepFaces(mainColumn, colTopZ, colBottomZ, bottomFace, topFace, tempCorbels); }
            catch (Exception ex) { _diag.AppendLine($"Column step faces failed: {ex.Message}"); }
            _diag.AppendLine($"Column underside steps added to Tier 1: {tempCorbels.Count - stepCount0}.");

            // De-duplicate corbel planes. Skip anything sitting on the column's top/bottom face
            // (those are already in the dimension) and anything at the same Z as one already kept.
            List<double> keptZ = new List<double>();
            foreach (var c in tempCorbels.OrderByDescending(c => c.Item2))
            {
                double z = c.Item2;
                if (Math.Abs(z - colTopZ) < GeomTolFt || Math.Abs(z - colBottomZ) < GeomTolFt) continue;
                if (keptZ.Any(k => Math.Abs(k - z) < GeomTolFt)) continue;
                corbelRefs.Add(c.Item1);
                keptZ.Add(z);
            }

            // Split hooks into the topmost hook (Tier 1) and the lower hooks (Tier 2)
            if (tempHooks.Count > 0)
            {
                var sortedHooks = tempHooks.OrderByDescending(h => h.Item2).ToList();
                topHookRef.Add(sortedHooks[0].Item1);

                double lastZ = sortedHooks[0].Item2;
                for (int i = 1; i < sortedHooks.Count; i++)
                {
                    if (Math.Abs(sortedHooks[i].Item2 - lastZ) > 0.05)
                    {
                        lowerHookRefs.Add(sortedHooks[i].Item1);
                        lastZ = sortedHooks[i].Item2;
                    }
                }
            }

            // Summary for the diagnostics dialog
            _diag.AppendLine();
            _diag.AppendLine($"Assembly members: {rebarCount} rebar, {corbelCount} corbel(s), {hookCount} hook(s), {dowelCount} dowel family instance(s).");
            _diag.AppendLine($"Corbel planes kept after de-duplication: {corbelRefs.Count}. Hooks: {tempHooks.Count}. Bottom dowel found: {(extremeBottomDowel != null ? "yes" : "NO")}.");
            if (dowelCount > 0)
                _diag.AppendLine($"Dowel probe: lowest dowel bbox is {dowelLowestMm:0.#} mm from the column bottom (negative = below). " +
                                 $"Horizontal faces: {dowelHorizFaces}, with usable references: {dowelHorizRefs}.");
            _diag.AppendLine("Families in the assembly (non-column):");
            foreach (var kv in roles.OrderBy(k => k.Value))
                _diag.AppendLine($"  {kv.Key}  ->  {kv.Value}");
        }


        // =====================================================================
        //  Lifting hooks
        // =====================================================================

        /// <summary>
        /// Centre of every given hook that is DRAWN in this view. The centre is taken from the hook's
        /// symbolic (2D) lines, i.e. the slot symbol you see in the section, not from its 3D bounding box
        /// (which also covers the loop and any hidden parts, so its middle is not where the hook is drawn).
        /// Hooks with no symbol in this view are ignored; if no hook has one, the bounding box is used instead.
        /// </summary>
        private List<TubeCenter> HookPoints(IEnumerable<FamilyInstance> hooks, bool includeNonVisible)
        {
            List<TubeCenter> drawn = new List<TubeCenter>();
            List<TubeCenter> fallback = new List<TubeCenter>();

            foreach (FamilyInstance fi in hooks)
            {
                double x0, x1, y0, y1;
                if (TryGetSymbolExtents(fi, includeNonVisible, out x0, out x1, out y0, out y1))
                {
                    drawn.Add(new TubeCenter { Tube = fi, X = (x0 + x1) / 2.0, Y = (y0 + y1) / 2.0, Z = HookWorldZ(fi), Source = "hook symbol in view", NativeTolMm = HookNativeTolMm });
                }
                else if (TryGetViewExtents(fi, out x0, out x1, out y0, out y1))
                {
                    fallback.Add(new TubeCenter { Tube = fi, X = (x0 + x1) / 2.0, Y = (y0 + y1) / 2.0, Z = HookWorldZ(fi), Source = "hook bounding box", NativeTolMm = HookNativeTolMm });
                }
            }

            if (drawn.Count > 0)
            {
                if (fallback.Count > 0)
                    _diag.AppendLine($"Lifting hooks: {fallback.Count} hook(s) have no symbol in this view and were ignored.");
                return drawn;
            }
            return fallback;
        }

        /// <summary>Extents of the 2D symbolic curves a family instance shows in this view (solids are ignored).</summary>
        private bool TryGetSymbolExtents(FamilyInstance inst, bool includeNonVisible, out double x0, out double x1, out double y0, out double y1)
        {
            x0 = y0 = double.MaxValue;
            x1 = y1 = double.MinValue;
            bool any = false;

            try
            {
                Options opts = new Options { View = _view, ComputeReferences = false, IncludeNonVisibleObjects = includeNonVisible };
                GeometryElement ge = inst.get_Geometry(opts);

                foreach (GeometryObject o in FlattenGeometry(ge))
                {
                    IEnumerable<XYZ> pts = null;
                    Curve curve = o as Curve;
                    PolyLine poly = o as PolyLine;
                    if (curve != null) pts = curve.Tessellate();
                    else if (poly != null) pts = poly.GetCoordinates();
                    if (pts == null) continue;

                    foreach (XYZ q in pts)
                    {
                        double qx = q.DotProduct(_right), qy = q.DotProduct(_up);
                        if (qx < x0) x0 = qx;
                        if (qx > x1) x1 = qx;
                        if (qy < y0) y0 = qy;
                        if (qy > y1) y1 = qy;
                        any = true;
                    }
                }
            }
            catch { }
            return any;
        }

        // =====================================================================
        //  Column analysis: body, corbels and blocks
        // =====================================================================

        /// <summary>
        /// Splits the column geometry into the body (largest solid) and any projecting solids
        /// (side corbels / top and bottom blocks), and finds the faces to dimension to.
        /// </summary>
        private ColumnParts AnalyseColumn(Element column)
        {
            ColumnParts p = new ColumnParts();
            try
            {
                Options opts = new Options { ComputeReferences = true, View = _view };
                GeometryElement ge = column.get_Geometry(opts);
                List<SolidInfo> solids = new List<SolidInfo>();

                foreach (GeometryObject o in FlattenGeometry(ge))
                {
                    Solid s = o as Solid;
                    if (s == null || s.Faces.Size == 0 || s.Volume <= 0) continue;

                    SolidInfo si = new SolidInfo { Solid = s, Volume = s.Volume };
                    foreach (Edge e in s.Edges)
                        foreach (XYZ q in e.Tessellate())
                        {
                            double qx = q.DotProduct(_right), qy = q.DotProduct(_up);
                            if (qx < si.MinX) si.MinX = qx;
                            if (qx > si.MaxX) si.MaxX = qx;
                            if (qy < si.MinY) si.MinY = qy;
                            if (qy > si.MaxY) si.MaxY = qy;
                            double qd = q.DotProduct(_dir);
                            if (qd < si.MinD) si.MinD = qd;
                            if (qd > si.MaxD) si.MaxD = qd;
                        }
                    if (si.MinX <= si.MaxX && si.MinY <= si.MaxY) solids.Add(si);
                }
                if (solids.Count == 0) return p;

                SolidInfo body = solids.OrderByDescending(sol => sol.Volume).First();
                p.Body = body;
                p.Left = FaceOf(body.Solid, -_right, false, _right);
                p.Right = FaceOf(body.Solid, _right, true, _right);
                p.Top = FaceOf(body.Solid, _up, true, _up);
                p.Bottom = FaceOf(body.Solid, -_up, false, _up);

                // sanity: the body must have a real width and height in this view
                if (p.Left != null && p.Right != null &&
                    p.Right.Origin.DotProduct(_right) - p.Left.Origin.DotProduct(_right) < 0.1)
                {
                    _diag.AppendLine("Body faces look degenerate (zero width) - falling back to the largest faces.");
                    p.Left = p.Right = p.Top = p.Bottom = null;
                }

                double minVolume = body.Volume * 0.01;
                foreach (SolidInfo si in solids)
                {
                    if (ReferenceEquals(si, body)) continue;
                    if (si.Volume < minVolume) { p.OtherSolids++; continue; }

                    if (si.MaxX <= body.MinX + SolidTolFt) p.LeftCorbel = Larger(p.LeftCorbel, si);
                    else if (si.MinX >= body.MaxX - SolidTolFt) p.RightCorbel = Larger(p.RightCorbel, si);
                    else if (si.MinY >= body.MaxY - SolidTolFt) p.TopBlock = Larger(p.TopBlock, si);
                    else if (si.MaxY <= body.MinY + SolidTolFt) p.BottomBlock = Larger(p.BottomBlock, si);
                    else
                    {
                        p.OtherSolids++;
                        FaceInfo otherFace = FaceOf(si.Solid, -_right, false, _right);
                        if (otherFace != null) p.OtherLeftFaces.Add(otherFace);
                    }
                }

                if (p.LeftCorbel != null) p.LeftCorbelOuter = FaceOf(p.LeftCorbel.Solid, -_right, false, _right);
                if (p.RightCorbel != null) p.RightCorbelOuter = FaceOf(p.RightCorbel.Solid, _right, true, _right);
                if (p.TopBlock != null)
                {
                    p.TopBlockTop = FaceOf(p.TopBlock.Solid, _up, true, _up);
                    p.TopBlockLeft = FaceOf(p.TopBlock.Solid, -_right, false, _right);
                    p.TopBlockRight = FaceOf(p.TopBlock.Solid, _right, true, _right);
                }
                if (p.BottomBlock != null)
                {
                    p.BottomBlockBottom = FaceOf(p.BottomBlock.Solid, -_up, false, _up);
                    p.BottomBlockLeft = FaceOf(p.BottomBlock.Solid, -_right, false, _right);
                    p.BottomBlockRight = FaceOf(p.BottomBlock.Solid, _right, true, _right);
                }

                // keep a record of every solid, to diagnose odd families
                _diag.AppendLine($"Column geometry: {solids.Count} solid(s).");
                int shown = 0;
                foreach (SolidInfo si in solids.OrderByDescending(sol => sol.Volume))
                {
                    if (shown++ >= 10) break;
                    _diag.AppendLine($"  solid {(ReferenceEquals(si, body) ? "(body) " : "")}volume {si.Volume * 28316.8466:0} L: " +
                                     $"x {(si.MinX - body.MinX) * 304.8:0}..{(si.MaxX - body.MinX) * 304.8:0}, " +
                                     $"y {(body.MaxY - si.MaxY) * 304.8:0}..{(body.MaxY - si.MinY) * 304.8:0} mm from the body's left/top.");
                }
            }
            catch (Exception ex)
            {
                _diag.AppendLine($"Column analysis failed: {ex.Message}");
            }
            return p;
        }

        private static SolidInfo Larger(SolidInfo current, SolidInfo candidate)
        {
            return current == null || candidate.Volume > current.Volume ? candidate : current;
        }

        /// <summary>
        /// The planar face of a solid whose normal points along normalDir, taken at the minimum or maximum
        /// position along axis (so for the "left" face: normal = -right, minimum position along right).
        /// </summary>
        private static FaceInfo FaceOf(Solid solid, XYZ normalDir, bool maxPosition, XYZ axis)
        {
            FaceInfo best = null;
            double bestPos = 0;
            foreach (Face f in solid.Faces)
            {
                PlanarFace pf = f as PlanarFace;
                if (pf == null || pf.Reference == null) continue;
                if (pf.FaceNormal.DotProduct(normalDir) < 0.95) continue;

                double pos = pf.Origin.DotProduct(axis);
                bool better = best == null
                    || (maxPosition ? pos > bestPos + 1e-6 : pos < bestPos - 1e-6)
                    || (Math.Abs(pos - bestPos) <= 1e-6 && pf.Area > best.Area);
                if (better)
                {
                    best = new FaceInfo { Ref = pf.Reference, Area = pf.Area, Origin = pf.Origin };
                    bestPos = pos;
                }
            }
            return best;
        }

        private void DescribeParts(ColumnParts p, double leftX, double topY)
        {
            if (p.Body == null)
            {
                _diag.AppendLine("Column solids could not be analysed - using the largest column faces.");
                return;
            }
            _diag.AppendLine("Projections found: " +
                $"left corbel {(p.LeftCorbel != null ? "yes" : "no")}, right corbel {(p.RightCorbel != null ? "yes" : "no")}, " +
                $"top block {(p.TopBlock != null ? "yes" : "no")}, bottom block {(p.BottomBlock != null ? "yes" : "no")}" +
                (p.OtherSolids > 0 ? $", {p.OtherSolids} other solid(s) ignored." : "."));
        }


        // =====================================================================
        //  Rebar points (end-on bars, i.e. bars running along the view direction)
        // =====================================================================

        /// <summary>
        /// Every rebar type that has bars sticking OUT of the part (dowel bars), each with one point per bar.
        /// Bars that stay inside the part are left out (ListInnerRebar = false): they are not drawn in the view, so a
        /// dimension to them would point at nothing. No type name has to be typed: whatever is found is offered.
        /// </summary>
        private List<BarSet> GetBarSets(List<Element> members)
        {
            Dictionary<string, BarSet> sets = new Dictionary<string, BarSet>(StringComparer.OrdinalIgnoreCase);
            HashSet<long> drawn = RebarDrawnInView();
            int notDrawn = 0;

            foreach (Element m in members)
            {
                Autodesk.Revit.DB.Structure.Rebar rb = m as Autodesk.Revit.DB.Structure.Rebar;
                if (rb == null) continue;

                // a bar that is not drawn in this view has nothing to dimension to
                if (drawn != null && !drawn.Contains(rb.Id.Value)) { notDrawn++; continue; }

                int count = 1;
                try { count = Math.Max(1, rb.NumberOfBarPositions); } catch { }

                List<TubeCenter> found = new List<TubeCenter>();
                for (int i = 0; i < count; i++)
                {
                    IList<Curve> curves = null;
                    try
                    {
                        curves = rb.GetCenterlineCurves(false, false, false,
                            Autodesk.Revit.DB.Structure.MultiplanarOption.IncludeOnlyPlanarCurves, i);
                    }
                    catch { continue; }
                    if (curves == null) continue;

                    bool hit = false;
                    foreach (Curve c in curves)
                    {
                        Line ln = c as Line;
                        if (ln == null) continue;

                        bool candidate;
                        TubeCenter tc = BarPoint(ln, out candidate);
                        if (candidate) hit = true;
                        if (tc != null && (tc.Projecting || ListInnerRebar)) found.Add(tc);
                    }

                    // all bars of one set run the same way: no straight bar along the view or the part at the first position = none at all
                    if (i == 0 && !hit) break;
                }
                if (found.Count == 0) continue;

                Element typeElem = _doc.GetElement(rb.GetTypeId());
                string typeName = typeElem != null ? typeElem.Name : "(unknown bar type)";

                BarSet bset;
                if (!sets.TryGetValue(typeName, out bset))
                {
                    double dia = 0;
                    Autodesk.Revit.DB.Structure.RebarBarType bt = typeElem as Autodesk.Revit.DB.Structure.RebarBarType;
                    if (bt != null)
                    {
                        try { dia = bt.BarModelDiameter * 304.8; } catch { }
                    }
                    bset = new BarSet { TypeName = typeName, DiaMm = dia };
                    sets[typeName] = bset;
                }

                foreach (TubeCenter c in found)
                    if (!bset.Points.Any(u => Math.Abs(u.X - c.X) < SamePositionFt && Math.Abs(u.Y - c.Y) < SamePositionFt))
                        bset.Points.Add(c);
            }

            if (notDrawn > 0)
                _diag.AppendLine($"Rebar: {notDrawn} bar set(s) of the part are not drawn in this view and were ignored.");

            return sets.Values.OrderBy(s => s.TypeName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Ids of the rebar that is drawn in the active view (not hidden, category on). Null when the view cannot be asked.</summary>
        private HashSet<long> RebarDrawnInView()
        {
            try
            {
                HashSet<long> ids = new HashSet<long>();
                foreach (Element e in new FilteredElementCollector(_doc, _view.Id).OfClass(typeof(Autodesk.Revit.DB.Structure.Rebar)))
                    if (!e.IsHidden(_view)) ids.Add(e.Id.Value);
                return ids;
            }
            catch (Exception ex)
            {
                _diag.AppendLine("Could not list the rebar drawn in this view (" + ex.Message + ") - all bars of the part are considered.");
                return null;
            }
        }

        /// <summary>
        /// The whole assembly as boxes in view coordinates: the body, the corbels / blocks cut from it and every
        /// corbel family (M_Rectangular Corbel, M_Sloped Corbel ...) that is part of it.
        /// </summary>
        private void BuildEnvelope(List<Element> members, ColumnParts p)
        {
            _envelope.Clear();

            EnvBox bodyBox = new EnvBox { X0 = _leftX, X1 = _rightX, Y0 = _bottomY, Y1 = _topY };
            if (p != null && p.Body != null && p.Body.MinD <= p.Body.MaxD)
            {
                bodyBox.D0 = p.Body.MinD;
                bodyBox.D1 = p.Body.MaxD;
                bodyBox.HasDepth = true;
            }
            _envelope.Add(bodyBox);

            if (p != null)
            {
                AddEnvelopeSolid(p.LeftCorbel);
                AddEnvelopeSolid(p.RightCorbel);
                AddEnvelopeSolid(p.TopBlock);
                AddEnvelopeSolid(p.BottomBlock);
            }

            int families = 0;
            foreach (Element m in members)
            {
                FamilyInstance fi = m as FamilyInstance;
                if (fi == null || fi.Symbol == null || (_column != null && fi.Id.Equals(_column.Id))) continue;
                if (!CorbelRegex.IsMatch((fi.Symbol.FamilyName ?? "") + " " + (fi.Symbol.Name ?? ""))) continue;

                double x0, x1, y0, y1;
                if (!TryGetViewExtents(fi, out x0, out x1, out y0, out y1)) continue;
                EnvBox b = new EnvBox { X0 = x0, X1 = x1, Y0 = y0, Y1 = y1 };
                double d0, d1;
                if (TryGetExtents(fi, _dir, out d0, out d1)) { b.D0 = d0; b.D1 = d1; b.HasDepth = true; }
                _envelope.Add(b);
                families++;
                if (p != null && (b.X0 < _leftX - SamePositionFt || b.X1 > _rightX + SamePositionFt)) p.FamilySides = true;
            }

            _diag.AppendLine($"Assembly outline for the bar test: {_envelope.Count} box(es) (body, corbel / block solids, {families} corbel famil{(families == 1 ? "y" : "ies")}).");
        }

        private void AddEnvelopeSolid(SolidInfo s)
        {
            if (s == null) return;
            EnvBox b = new EnvBox { X0 = s.MinX, X1 = s.MaxX, Y0 = s.MinY, Y1 = s.MaxY };
            if (s.MinD <= s.MaxD) { b.D0 = s.MinD; b.D1 = s.MaxD; b.HasDepth = true; }
            _envelope.Add(b);
        }

        /// <summary>True when the point lies more than ProjectTolFt outside every box of the assembly.</summary>
        private bool OutsideAssembly(double x, double y, double z)
        {
            if (_envelope.Count == 0) return false;
            foreach (EnvBox b in _envelope)
            {
                if (x < b.X0 - ProjectTolFt || x > b.X1 + ProjectTolFt) continue;
                if (y < b.Y0 - ProjectTolFt || y > b.Y1 + ProjectTolFt) continue;
                if (b.HasDepth && (z < b.D0 - ProjectTolFt || z > b.D1 + ProjectTolFt)) continue;
                return false;
            }
            return true;
        }

        /// <summary>
        /// A bar piece from A to B sticks out when one end (or both, crossing the whole assembly) lies outside it while the
        /// piece still touches the assembly. aOut / bOut say which end is outside.
        /// </summary>
        private bool SticksOut(double xa, double ya, double za, double xb, double yb, double zb, out bool aOut, out bool bOut)
        {
            aOut = OutsideAssembly(xa, ya, za);
            bOut = OutsideAssembly(xb, yb, zb);
            if (!aOut && !bOut) return false;
            if (aOut && bOut) return !OutsideAssembly((xa + xb) / 2.0, (ya + yb) / 2.0, (za + zb) / 2.0);
            return true;
        }

        /// <summary>
        /// One straight piece of a bar. It counts as a dowel bar only when one end sticks out of the WHOLE assembly (body,
        /// corbels, blocks, corbel families - not just the body, so bars that end inside a corbel are not dowels).
        /// End-on (along the view direction): its position. In the view plane and vertical / horizontal: the tip that sticks
        /// out. Anything else is not a dowel bar (null).
        /// candidate = the piece runs square to the view or along the part (so the rest of the set is worth looking at).
        /// </summary>
        private TubeCenter BarPoint(Line ln, out bool candidate)
        {
            candidate = false;
            XYZ d = ln.Direction;
            XYZ p0 = ln.GetEndPoint(0), p1 = ln.GetEndPoint(1);
            double dd = Math.Abs(d.DotProduct(_dir)), du = Math.Abs(d.DotProduct(_up)), dr = Math.Abs(d.DotProduct(_right));

            double x0 = p0.DotProduct(_right), y0 = p0.DotProduct(_up), z0 = p0.DotProduct(_dir);
            double x1 = p1.DotProduct(_right), y1 = p1.DotProduct(_up), z1 = p1.DotProduct(_dir);
            bool aOut, bOut;

            if (dd >= 0.98)
            {
                candidate = true;
                bool proj = SticksOut(x0, y0, z0, x1, y1, z1, out aOut, out bOut);
                return new TubeCenter
                {
                    X = x0,
                    Y = y0,
                    Projecting = proj,
                    Source = proj ? "dowel bar (end-on)" : "rebar"
                };
            }

            if (du >= 0.98)
            {
                candidate = true;
                if (!SticksOut(x0, y0, z0, x1, y1, z1, out aOut, out bOut)) return null;
                double tipY = aOut && bOut ? Math.Max(y0, y1) : (aOut ? y0 : y1);
                return new TubeCenter { X = (x0 + x1) / 2.0, Y = tipY, Projecting = true, Source = "dowel bar" };
            }

            if (dr >= 0.98)
            {
                candidate = true;
                if (!SticksOut(x0, y0, z0, x1, y1, z1, out aOut, out bOut)) return null;
                double tipX = aOut && bOut ? Math.Max(x0, x1) : (aOut ? x0 : x1);
                return new TubeCenter { X = tipX, Y = (y0 + y1) / 2.0, Projecting = true, Source = "dowel bar" };
            }

            return null;
        }

        private void DescribeBarSets(List<BarSet> sets)
        {
            if (sets.Count == 0)
            {
                _diag.AppendLine("Rebar: no dowel bars (bars sticking out of the part) were found.");
                return;
            }
            foreach (BarSet s in sets)
                _diag.AppendLine($"Rebar type '{s.TypeName}'" + (s.DiaMm > 0 ? $" (dia {s.DiaMm:0.#} mm)" : "") +
                                 $": {s.Points.Count} bar point(s) kept, {s.Points.Count(p => p.Projecting)} projecting.");
        }

        private static bool InsideSolid(SolidInfo s, double x, double y)
        {
            return s != null &&
                   x >= s.MinX - SolidTolFt && x <= s.MaxX + SolidTolFt &&
                   y >= s.MinY - SolidTolFt && y <= s.MaxY + SolidTolFt;
        }

        private static string RegionOf(ColumnParts p, double x, double y)
        {
            if (InsideSolid(p.LeftCorbel, x, y)) return "left corbel";
            if (InsideSolid(p.RightCorbel, x, y)) return "right corbel";
            if (InsideSolid(p.TopBlock, x, y)) return "top block";
            if (InsideSolid(p.BottomBlock, x, y)) return "bottom block";
            return "body";
        }


        // =====================================================================
        //  POP-UP
        // =====================================================================

        /// <summary>What the user chose for the column body in the pop-up (the detected groups carry their own choices).</summary>
        private class ColumnDimChoice
        {
            public bool IsElevation;

            public bool OverallLength = true;
            public string LengthLabel = "LENGTH";
            public bool OverallWidth = true;
            public string WidthLabel = "WIDTH";
            public bool CentreLength = false;
            public string CentreLabel = "L2";
            public bool CentreVertical = false;
            public bool Corbel = false;
            public string CorbelLabel = "CORBEL";

            // elevation: left-hand tiers
            public bool Tier1 = true, Tier2 = true, Tier3 = true, Tier4 = true;
            public string Tier2Label = "L2";
            public string Tier3Label = "HEIGHT";

            public string SnapBarType = "";    // section: measure sleeves / embeds to this rebar type ("" = their own centre)

            public bool AnyChosen(List<DetectedGroup> groups)
            {
                if (groups.Any(g => g.WantH || g.WantV)) return true;
                return IsElevation
                    ? OverallLength || CentreLength || Corbel || Tier1 || Tier2 || Tier3 || Tier4
                    : OverallLength || OverallWidth || CentreLength || CentreVertical || Corbel;
            }

            public ColumnDimChoice Clone()
            {
                return (ColumnDimChoice)MemberwiseClone();
            }
        }

        /// <summary>
        /// Pop-up generated from the analysis of the selected part: only dimensions that have something to measure
        /// are offered, and one row is listed for every embed type / rebar type that was found.
        /// </summary>
        private class DimensionForm : WF.Form
        {
            private class GroupRow
            {
                public DetectedGroup Group;
                public WF.Label Name;
                public WF.CheckBox H, V;
                public WF.TextBox Label;
                public WF.ComboBox Measure;
                public WF.Button Up, Down;
            }

            private readonly ColumnDimChoice _start;
            private readonly List<DetectedGroup> _groups;
            private readonly bool _elevation;
            private readonly PartKind _kind;
            private readonly List<GroupRow> _rows = new List<GroupRow>();
            private readonly List<WF.CheckBox> _all = new List<WF.CheckBox>();
            private readonly WF.ToolTip _tip = new WF.ToolTip();
            private readonly WF.Panel _panel;
            private int _rowsTop;

            private WF.CheckBox _chkLength, _chkWidth, _chkCentre, _chkCentreV, _chkCorbel, _chkT1, _chkT2, _chkT3, _chkT4;
            private WF.TextBox _txtLength, _txtWidth, _txtCentre, _txtCorbel, _txtT2, _txtT3;
            private WF.ComboBox _cmbSnap;

            /// <summary>Set when the user switches the view kind; the caller then rebuilds the pop-up for that kind.</summary>
            public bool RequestedElevation;

            /// <summary>Set when the user changes the part type (column / wall / beam); the caller rebuilds the pop-up.</summary>
            public PartKind RequestedKind;

            public DimensionForm(ColumnDimChoice start, string findings, List<DetectedGroup> groups, ElevProbe probe,
                ColumnParts parts, bool elevation, List<string> barTypes, PartKind partKind)
            {
                _start = start;
                _groups = groups;
                _elevation = elevation;
                _kind = partKind;
                RequestedElevation = elevation;
                RequestedKind = partKind;
                string nm = KindName(partKind);
                string heightWord = partKind == PartKind.Beam ? "depth" : "height";
                string t3Label = start.Tier3Label;
                if (string.IsNullOrWhiteSpace(t3Label) || t3Label == "HEIGHT" || t3Label == "DEPTH")
                    t3Label = partKind == PartKind.Beam ? "DEPTH" : "HEIGHT";

                // the top row of an elevation of a column is its WIDTH; on a wall or beam (and in a section) it is the LENGTH
                bool columnElevation = elevation && partKind == PartKind.Column;
                string lengthLabel = start.LengthLabel;
                if (string.IsNullOrWhiteSpace(lengthLabel) || lengthLabel == "LENGTH" || lengthLabel == "WIDTH")
                    lengthLabel = columnElevation ? "WIDTH" : "LENGTH";

                Text = "Smart Dimensioning - " + KindName(partKind);
                FormBorderStyle = WF.FormBorderStyle.FixedDialog;
                StartPosition = WF.FormStartPosition.CenterScreen;
                MaximizeBox = false;
                MinimizeBox = false;
                ShowInTaskbar = false;
                Font = new SD.Font("Segoe UI", 9f);
                ClientSize = new SD.Size(864, 700);

                // ---- view kind (detected from the view, can be overridden)
                Controls.Add(new WF.Label { Text = "View kind:", Left = 14, Top = 16, Width = 84 });
                WF.ComboBox kind = new WF.ComboBox
                {
                    Left = 100,
                    Top = 12,
                    Width = 330,
                    DropDownStyle = WF.ComboBoxStyle.DropDownList
                };
                kind.Items.AddRange(new object[]
                {
                    "Elevation (looking at a side of the " + nm + ")",
                    "Section / plan (looking along the " + nm + ")"
                });
                kind.SelectedIndex = elevation ? 0 : 1;
                kind.SelectedIndexChanged += (sender, args) =>
                {
                    bool wantElevation = kind.SelectedIndex == 0;
                    if (wantElevation == _elevation) return;
                    RequestedElevation = wantElevation;
                    DialogResult = WF.DialogResult.Retry;
                    Close();
                };
                Controls.Add(kind);

                // ---- part type (detected, can be overridden)
                Controls.Add(new WF.Label { Text = "Part:", Left = 450, Top = 16, Width = 40 });
                WF.ComboBox partBox = new WF.ComboBox
                {
                    Left = 492,
                    Top = 12,
                    Width = 170,
                    DropDownStyle = WF.ComboBoxStyle.DropDownList
                };
                partBox.Items.AddRange(new object[] { "Column", "Wall", "Beam", "Other element" });
                partBox.SelectedIndex = (int)partKind;
                partBox.SelectedIndexChanged += (sender, args) =>
                {
                    PartKind chosenKind = (PartKind)partBox.SelectedIndex;
                    if (chosenKind == _kind) return;
                    RequestedKind = chosenKind;
                    DialogResult = WF.DialogResult.Retry;
                    Close();
                };
                Controls.Add(partBox);

                // ---- what was found
                Controls.Add(new WF.Label
                {
                    Text = findings,
                    Left = 14,
                    Top = 44,
                    Width = 836,
                    Height = 68,
                    ForeColor = SD.Color.DimGray
                });

                _panel = new WF.Panel
                {
                    Left = 12,
                    Top = 116,
                    Width = 840,
                    Height = 500,
                    AutoScroll = true,
                    BorderStyle = WF.BorderStyle.FixedSingle
                };
                Controls.Add(_panel);

                int y = 6;

                // ---- the column itself
                AddHeader(KindTitle(partKind) + " body", ref y);
                AddRow("Overall " + (columnElevation ? "width" : "length") + " (horizontal)", start.OverallLength, lengthLabel,
                       ref y, out _chkLength, out _txtLength);
                if (!elevation)
                    AddRow("Overall width (vertical)", start.OverallWidth, start.WidthLabel, ref y, out _chkWidth, out _txtWidth);
                AddRow("Centre dimension (left | centre | right)", start.CentreLength, start.CentreLabel, ref y, out _chkCentre, out _txtCentre);
                if (!elevation)
                    AddCheck("Centre dimension also vertical (top | centre | bottom)", start.CentreVertical, ref y, out _chkCentreV);

                if (parts.HasSideProjections || parts.HasEndProjections)
                    AddRow("CORBEL - outer faces of the corbels / blocks", start.Corbel, start.CorbelLabel, ref y, out _chkCorbel, out _txtCorbel);
                else
                    AddNote("No projecting corbels, nibs or blocks were found on this " + nm + " - no CORBEL dimension offered.", ref y);

                // ---- elevation: left-hand tiers, only those that have something to dimension to
                if (elevation)
                {
                    bool unknown = probe == null || probe.Failed;
                    AddHeader("Vertical dimensions left of the " + nm, ref y);

                    if (unknown || probe.Corbels + probe.TopHooks > 0)
                        AddCheck("Tier 1 - corbel, head and top-hook levels" +
                                 (unknown ? "" : "   (" + probe.Corbels + " corbel / step level(s), " + probe.TopHooks + " top hook)"),
                                 start.Tier1, ref y, out _chkT1);
                    if (unknown || probe.LowerHooks > 0)
                        AddRow("Tier 2 - lifting hook levels" + (unknown ? "" : "   (" + probe.LowerHooks + ")"),
                               start.Tier2, start.Tier2Label, ref y, out _chkT2, out _txtT2);
                    AddRow("Tier 3 - overall " + heightWord + (!unknown && probe.Dowel ? " (+ dowel)" : ""),
                           start.Tier3, t3Label, ref y, out _chkT3, out _txtT3);
                    if (unknown || probe.Dowel)
                        AddCheck("Tier 4 - overall " + heightWord + " including the dowel below the " + nm, start.Tier4, ref y, out _chkT4);
                }

                // ---- every embed type and rebar type that was found
                AddHeader("Detected elements" + (elevation
                    ? "  -  H = row above the " + nm + ", V = tier on its left"
                    : "  -  H = row above the section, V = tier left of it"), ref y);
                AddText("Element found", 18, y, 330);
                AddText("H", 356, y, 24);
                AddText("V", 398, y, 24);
                AddText("Label", 436, y, 120);
                AddText("Measure to", 570, y, 130);
                AddText("Order", 736, y, 60);
                y += 24;

                _rowsTop = y;
                foreach (DetectedGroup g in groups) AddGroupRow(g);
                LayoutRows();
                y = _rowsTop + groups.Count * 30 + 6;

                if (groups.Count == 0)
                    AddNote("No embeds, dowel bars, notches or openings were found in the selected part.", ref y);
                else
                    AddNote("The order of the rows is the stacking order: the first row is placed nearest the " + nm + ".", ref y);

                // ---- section: measure sleeves / embeds to a rebar centre
                bool haveEmbeds = groups.Any(g => g.Kind == GroupKind.Sleeve || g.Kind == GroupKind.Embed);
                if (!elevation && barTypes.Count > 0 && haveEmbeds)
                {
                    y += 4;
                    AddText("Measure sleeves / embeds to the centre of this rebar when one is within 60 mm:", 18, y + 3, 496);
                    _cmbSnap = new WF.ComboBox
                    {
                        Left = 520,
                        Top = y,
                        Width = 260,
                        DropDownStyle = WF.ComboBoxStyle.DropDownList
                    };
                    _cmbSnap.Items.Add("(no - use their own centre)");
                    foreach (string t in barTypes) _cmbSnap.Items.Add(t);
                    int sel = barTypes.FindIndex(t => string.Equals(t, start.SnapBarType, StringComparison.OrdinalIgnoreCase));
                    _cmbSnap.SelectedIndex = sel >= 0 ? sel + 1 : 0;
                    _panel.Controls.Add(_cmbSnap);
                    y += 32;
                }

                // ---- buttons
                int panelHeight = Math.Min(Math.Max(y + 10, 160), 520);
                _panel.Height = panelHeight;
                int by = _panel.Top + panelHeight + 10;

                WF.Button all = new WF.Button { Text = "Select all", Left = 14, Top = by, Width = 90, Height = 28 };
                WF.Button none = new WF.Button { Text = "Clear all", Left = 110, Top = by, Width = 90, Height = 28 };
                WF.Button ok = new WF.Button { Text = "OK", Left = 664, Top = by, Width = 88, Height = 28, DialogResult = WF.DialogResult.OK };
                WF.Button cancel = new WF.Button { Text = "Cancel", Left = 762, Top = by, Width = 88, Height = 28, DialogResult = WF.DialogResult.Cancel };
                all.Click += (sender, args) => { foreach (WF.CheckBox c in _all) if (c.Enabled) c.Checked = true; };
                none.Click += (sender, args) => { foreach (WF.CheckBox c in _all) c.Checked = false; };
                Controls.Add(all);
                Controls.Add(none);
                Controls.Add(ok);
                Controls.Add(cancel);
                AcceptButton = ok;
                CancelButton = cancel;

                ClientSize = new SD.Size(864, by + 44);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _tip.Dispose();
                base.Dispose(disposing);
            }

            /// <summary>
            /// The user's choices. Rows that were not offered are off. The detected groups receive their own
            /// choices (and the order of the rows); 'memory' is what is remembered for the next run.
            /// </summary>
            public ColumnDimChoice Read(out ColumnDimChoice memory)
            {
                List<DetectedGroup> ordered = new List<DetectedGroup>();
                foreach (GroupRow r in _rows)
                {
                    DetectedGroup g = r.Group;
                    g.WantH = r.H.Checked;
                    g.WantV = r.V.Checked;
                    g.Label = r.Label.Text.Trim();
                    if (!g.FixedMeasure && r.Measure.SelectedIndex >= 0)
                        g.Measure = (MeasureTo)r.Measure.SelectedIndex;
                    ordered.Add(g);
                }
                _groups.Clear();
                _groups.AddRange(ordered);

                ColumnDimChoice o = new ColumnDimChoice
                {
                    IsElevation = _elevation,
                    OverallLength = false,
                    OverallWidth = false,
                    CentreLength = false,
                    CentreVertical = false,
                    Corbel = false,
                    Tier1 = false,
                    Tier2 = false,
                    Tier3 = false,
                    Tier4 = false
                };
                memory = _start.Clone();
                memory.IsElevation = _elevation;

                if (_chkLength != null)
                {
                    o.OverallLength = memory.OverallLength = _chkLength.Checked;
                    o.LengthLabel = memory.LengthLabel = _txtLength.Text.Trim();
                }
                if (_chkWidth != null)
                {
                    o.OverallWidth = memory.OverallWidth = _chkWidth.Checked;
                    o.WidthLabel = memory.WidthLabel = _txtWidth.Text.Trim();
                }
                if (_chkCentre != null)
                {
                    o.CentreLength = memory.CentreLength = _chkCentre.Checked;
                    o.CentreLabel = memory.CentreLabel = _txtCentre.Text.Trim();
                }
                if (_chkCentreV != null) o.CentreVertical = memory.CentreVertical = _chkCentreV.Checked;
                if (_chkCorbel != null)
                {
                    o.Corbel = memory.Corbel = _chkCorbel.Checked;
                    o.CorbelLabel = memory.CorbelLabel = _txtCorbel.Text.Trim();
                }

                if (_chkT1 != null) o.Tier1 = memory.Tier1 = _chkT1.Checked;
                if (_chkT2 != null)
                {
                    o.Tier2 = memory.Tier2 = _chkT2.Checked;
                    o.Tier2Label = memory.Tier2Label = _txtT2.Text.Trim();
                }
                if (_chkT3 != null)
                {
                    o.Tier3 = memory.Tier3 = _chkT3.Checked;
                    o.Tier3Label = memory.Tier3Label = _txtT3.Text.Trim();
                }
                if (_chkT4 != null) o.Tier4 = memory.Tier4 = _chkT4.Checked;

                if (_cmbSnap != null)
                {
                    string snap = _cmbSnap.SelectedIndex > 0 ? _cmbSnap.SelectedItem.ToString() : "";
                    o.SnapBarType = memory.SnapBarType = snap;
                }
                return o;
            }

            // ----- layout helpers -----
            private void AddHeader(string text, ref int y)
            {
                y += 4;
                _panel.Controls.Add(new WF.Label
                {
                    Text = text,
                    Left = 10,
                    Top = y,
                    Width = 740,
                    Height = 20,
                    Font = new SD.Font("Segoe UI", 9f, SD.FontStyle.Bold)
                });
                y += 26;
            }

            private void AddText(string text, int x, int y, int w)
            {
                _panel.Controls.Add(new WF.Label { Text = text, Left = x, Top = y, Width = w, Height = 20 });
            }

            private void AddNote(string text, ref int y)
            {
                _panel.Controls.Add(new WF.Label
                {
                    Text = text,
                    Left = 18,
                    Top = y,
                    Width = 730,
                    Height = 20,
                    ForeColor = SD.Color.DimGray
                });
                y += 24;
            }

            private void AddCheck(string text, bool isChecked, ref int y, out WF.CheckBox chk)
            {
                chk = new WF.CheckBox { Text = text, Left = 18, Top = y, Width = 730, Height = 22, Checked = isChecked };
                _panel.Controls.Add(chk);
                _all.Add(chk);
                y += 26;
            }

            private void AddRow(string text, bool isChecked, string label, ref int y, out WF.CheckBox chk, out WF.TextBox txt)
            {
                chk = new WF.CheckBox { Text = text, Left = 18, Top = y, Width = 420, Height = 22, Checked = isChecked };
                WF.Label l = new WF.Label { Text = "Label:", Left = 446, Top = y + 3, Width = 44, Height = 20 };
                txt = new WF.TextBox { Left = 494, Top = y, Width = 150, Text = label ?? "" };
                _panel.Controls.Add(chk);
                _panel.Controls.Add(l);
                _panel.Controls.Add(txt);
                _all.Add(chk);
                y += 28;
            }

            private void AddGroupRow(DetectedGroup g)
            {
                bool isBar = g.FixedMeasure;
                GroupRow r = new GroupRow { Group = g };

                bool showCount = !isBar || g.IsCorbel;
                r.Name = new WF.Label { Text = g.Title + (showCount ? "  x" + g.Count : ""), Left = 18, Width = 330, Height = 20, AutoEllipsis = true };
                _tip.SetToolTip(r.Name, g.Title + (showCount ? "  x" + g.Count : ""));
                r.H = new WF.CheckBox { Left = 356, Width = 22, Height = 22, Checked = g.WantH };
                r.V = new WF.CheckBox { Left = 398, Width = 22, Height = 22, Checked = g.WantV };
                r.Label = new WF.TextBox { Left = 436, Width = 126, Text = g.Label ?? "" };

                r.Measure = new WF.ComboBox { Left = 570, Width = 156, DropDownStyle = WF.ComboBoxStyle.DropDownList };
                if (isBar)
                {
                    r.Measure.Items.Add(g.Kind == GroupKind.Rebar ? "Bar centre" : g.IsCorbel ? "Outer faces" : g.IsCircleFallback ? "Circle centre" : "Face positions");
                    r.Measure.SelectedIndex = 0;
                    r.Measure.Enabled = false;
                }
                else
                {
                    r.Measure.Items.AddRange(new object[]
                    {
                        "Centre", "Top edge", "Hook slot - skip top", "Hook slot - all",
                        "End plane (inner end)", "Edges (both sides)"
                    });
                    r.Measure.SelectedIndex = (int)g.Measure;
                }

                r.Up = new WF.Button { Text = "Up", Left = 734, Width = 34, Height = 24 };
                r.Down = new WF.Button { Text = "Dn", Left = 770, Width = 34, Height = 24 };
                r.Up.Click += (sender, args) => MoveRow(r, -1);
                r.Down.Click += (sender, args) => MoveRow(r, 1);

                _panel.Controls.Add(r.Name);
                _panel.Controls.Add(r.H);
                _panel.Controls.Add(r.V);
                _panel.Controls.Add(r.Label);
                _panel.Controls.Add(r.Measure);
                _panel.Controls.Add(r.Up);
                _panel.Controls.Add(r.Down);
                _rows.Add(r);
                _all.Add(r.H);
                _all.Add(r.V);
            }

            private void MoveRow(GroupRow row, int delta)
            {
                int i = _rows.IndexOf(row);
                int j = i + delta;
                if (i < 0 || j < 0 || j >= _rows.Count) return;
                _rows.RemoveAt(i);
                _rows.Insert(j, row);
                LayoutRows();
            }

            private void LayoutRows()
            {
                for (int i = 0; i < _rows.Count; i++)
                {
                    GroupRow r = _rows[i];
                    int y = _rowsTop + i * 30;
                    r.Name.Top = y + 3;
                    r.H.Top = y + 1;
                    r.V.Top = y + 1;
                    r.Label.Top = y;
                    r.Measure.Top = y;
                    r.Up.Top = y - 1;
                    r.Down.Top = y - 1;
                    r.Up.Enabled = i > 0;
                    r.Down.Enabled = i < _rows.Count - 1;
                }
            }
        }
    }
    internal class Win32Owner : WF.IWin32Window
    {
        public IntPtr Handle { get; private set; }
        public Win32Owner(IntPtr handle) { Handle = handle; }
    }

    public class SectionAssemblyFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) =>
            elem is FamilyInstance || elem is AssemblyInstance || elem is Autodesk.Revit.DB.Structure.Rebar ||
            elem is Wall || elem is Floor;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }
}