using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Commands.Bridge;
using RevitMCPCommandSet.Commands.Views;
using RevitMCPSDK.API.Interfaces;

internal static class Program
{
    static int errors;
    internal static void Check(bool ok, string note)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + note);
        if (!ok)
            errors++;
    }
    internal static bool Error(Action action, params string[] fragments)
    {
        try
        {
            action();
            return false;
        }
        catch (Exception e)
        {
            return fragments.All(fragment => e.Message.Contains(fragment));
        }
    }
    static string directory;
    static void Emit(ImageExportOptions o, int height, bool noise)
    {
        directory = Path.GetDirectoryName(o.FilePath);
        byte[] pixels = new byte[height * 3 * o.PixelSize];
        if (noise)
            new Random(94).NextBytes(pixels);
        var bitmap = BitmapSource.Create(o.PixelSize, height, 96, 96, PixelFormats.Rgb24, null, pixels, 3 * o.PixelSize);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var f = File.Create(o.FilePath + " - Test.png");
        encoder.Save(f);
    }
    sealed class Registry : ICommandRegistry
    {
        public bool TryGetCommand(string name, out IRevitCommand command)
        {
            command = null;
            return name is not ("activate_view_in_revit" or "get_selection_state_in_revit" or "get_document_changes");
        }
    }
    static int Main()
    {
        var doc = new Document();
        var plan = new View { Id = new(1), Name = "Plan", ViewType = ViewType.FloorPlan };
        var otherView = new View { Id = new(2), Name = "Other", ViewType = ViewType.FloorPlan };
        var sheet = new View { Id = new(3), Name = "Other", ViewType = ViewType.DrawingSheet };
        var template = new View { Id = new(4), Name = "Plan", IsTemplate = true };
        doc.Elements.AddRange([plan, otherView, sheet, template]);
        var app = new UIApplication { ActiveUIDocument = new UIDocument { Document = doc, ActiveView = otherView } };
        var caps = new GetBridgeCapabilitiesCommand(app);
        JObject reported = (JObject)caps.Execute(null, "c");
        var methods = reported["methods"].Values<string>().ToArray();
        Check((int)reported["protocol"] == 2 && methods.Contains("activate_view_in_revit") && methods.Contains("export_view_image_in_revit"), "capabilities protocol and view methods");
        var filtered = new GetBridgeCapabilitiesCommand(app, new Registry());
        var filteredReport = (JObject)filtered.Execute(null, "c");
        var registered = filteredReport["methods"].Values<string>().ToArray();
        Check(!registered.Contains("activate_view_in_revit") && registered.Contains("export_view_image_in_revit"), "capabilities respects registration");
        Check((bool)reported["features"]["activate_view_by_id"] && !(bool)filteredReport["features"]["activate_view_by_id"],
            "activate_view_by_id follows activation command registration");
        Check(methods.Contains("get_selection_state_in_revit") && !registered.Contains("get_selection_state_in_revit")
            && !methods.Contains("trigger_selection_in_revit"), "capabilities reports only the registered selection observer");
        SelectionStateChecks.Run();
        Check(methods.Contains("get_document_state") && methods.Contains("get_document_changes") &&
            (bool)reported["features"]["document_changes"] && !(bool)filteredReport["features"]["document_changes"],
            "document_changes requires both registered commands");
        DocumentChangeChecks.Run();
        CheckActivation(app, doc, plan);
        CheckExport(app, doc, plan, otherView);
        return errors > 0 ? 1 : 0;
    }

    static void CheckActivation(UIApplication app, Document doc, View plan)
    {
        var activate = new ActivateViewCommand(app);
        JObject Call(string name) => (JObject)activate.Execute(new JObject { ["name"] = name }, "a");
        JObject ById(long id) => (JObject)activate.Execute(new JObject { ["view_id"] = id }, "a");
        var response = Call("plan");
        Check(response.Count == 3 && (string)response["view_name"] == "Plan" && (long)response["view_id"] == 1 && (string)response["view_type"] == "FloorPlan" && app.ActiveUIDocument.ActiveView == plan, "activate unique and ignore template");
        Check(Error(() => Call("Other"), "Several views are named 'Other'. Matching views: Other (FloorPlan, id 2), Other (DrawingSheet, id 3)")
            && app.ActiveUIDocument.ActiveView == plan, "duplicate lists both candidates");
        Check(Error(() => Call("missing"), "Plan", "Other"), "missing name lists candidates");

        // Shares its name and the low 32 bits of its ID with the floor plan.
        const long ceilingId = 4294967298;
        var ceiling = new View { Id = new(ceilingId), Name = "Other", ViewType = ViewType.CeilingPlan };
        doc.Elements.Add(ceiling);
        var byId = ById(ceilingId);
        Check(byId.Count == 3 && (long)byId["view_id"] == ceilingId && (string)byId["view_name"] == "Other"
            && (string)byId["view_type"] == "CeilingPlan" && app.ActiveUIDocument.ActiveView == ceiling, "activate a same-name view by 64-bit ID");
        Check(JToken.DeepEquals(byId, ById(ceilingId)), "activate the already active view by ID");

        doc.Elements.Add(new Element { Id = new(5) });
        void CheckUnavailable(long id)
        {
            Check(ArgumentMessage(() => ById(id)) == $"View id {id} was not found or cannot be opened."
                && app.ActiveUIDocument.ActiveView == ceiling, $"unavailable view ID {id} leaves the active view in place");
        }
        CheckUnavailable(4); // Template
        CheckUnavailable(5); // Non-view element
        CheckUnavailable(long.MaxValue); // Missing
        foreach (var type in new[] { ViewType.Internal, ViewType.ProjectBrowser, ViewType.SystemBrowser, ViewType.Undefined })
        {
            long id = 100 + (int)type;
            doc.Elements.Add(new View { Id = new(id), Name = type.ToString(), ViewType = type });
            CheckUnavailable(id);
        }

        doc.IsModifiable = true;
        const string guard = "Finish the active edit or read-only operation before switching views.";
        Check(Error(() => Call("Plan"), guard) && Error(() => ById(1), guard), "transaction guard for both selectors");
        doc.IsModifiable = false;
        doc.IsReadOnly = true;
        Check(Error(() => Call("Plan"), guard) && Error(() => ById(1), guard), "read-only guard for both selectors");
        doc.IsReadOnly = false;
        void CheckInvalid(JObject parameters)
        {
            Check(ArgumentMessage(() => activate.Execute(parameters, "a"))?.Contains("exactly one") == true,
                $"reject invalid activation parameters {parameters?.ToString(Newtonsoft.Json.Formatting.None) ?? "null"}");
        }
        CheckInvalid(null);
        CheckInvalid(new JObject());
        CheckInvalid(new JObject { ["name"] = "Plan", ["view_id"] = 1 });
        CheckInvalid(new JObject { ["name"] = "Plan", ["view_id"] = null });
        CheckInvalid(new JObject { ["name"] = null, ["view_id"] = 1 });
        foreach (var value in new JToken[] { null, "", "  ", 1 })
            CheckInvalid(new JObject { ["name"] = value });
        foreach (var value in new JToken[] { null, 0, -1, "1", 1.0, true, JToken.Parse("9223372036854775808") })
            CheckInvalid(new JObject { ["view_id"] = value });

        app.Withhold = true;
        Check(Error(() => Call("Plan"), "did not start"), "queued view request withdraws");
        app.Delayed.Execute(app);
        app.Withhold = false;
    }

    static string ArgumentMessage(Action action)
    {
        try { action(); }
        catch (ArgumentException ex) { return ex.Message; }
        return null;
    }

    static void CheckExport(UIApplication app, Document doc, View plan, View otherView)
    {
        var export = new ExportViewImageCommand(app);
        app.ActiveUIDocument.ActiveView = plan;
        JObject Call(JObject p) => (JObject)export.Execute(p, "e");
        string tmp = Path.GetTempPath();
        var before = Directory.GetDirectories(tmp, "revit-bridge-*").ToHashSet();
        doc.ExportImage = options =>
        {
            Check(options.ExportRange == ExportRange.VisibleRegionOfCurrentView && options.PixelSize == 1600, "default current view and width");
            Emit(options, 80, false);
        };
        var response = Call(new JObject());
        Check(response.Count == 4 && (int)response["width"] == 1600 && (int)response["height"] == 80 && (string)response["view_name"] == "Plan", "default response");
        Check(!Directory.Exists(directory), "cleanup on success");
        foreach (var (height, expectedWidth) in new[] { (330, 1200), (880, 800), (1500, 0) })
        {
            doc.ExportImage = options =>
            {
                Check(options.ExportRange == ExportRange.SetOfViews && options.Selected.Single() == otherView.Id &&
                    app.ActiveUIDocument.ActiveView == plan, "inactive view exports in place");
                Emit(options, height, true);
            };
            var args = new JObject { ["view_id"] = 2 };
            if (expectedWidth == 0)
                Check(Error(() => Call(args), "exceeds"), "too large at 800");
            else
            {
                var result = Call(args);
                byte[] raw = Convert.FromBase64String((string)result["png_base64"]);
                using var ms = new MemoryStream(raw);
                var image = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                Check((int)result["width"] == expectedWidth && image.PixelWidth == (int)result["width"] &&
                    image.PixelHeight == (int)result["height"] && raw.Length <= 1024 * 1024, "actual dimensions and cap at " + expectedWidth);
            }
            Check(!Directory.Exists(directory), "cleanup after size fallback");
        }
        doc.ExportImage = options => Emit(options, 3000, true);
        Check(Error(() => Call(new JObject { ["width"] = 640 }), "exceeds"), "narrow requests never upscale");
        doc.ExportImage = options =>
        {
            Emit(options, 50, false);
            throw new Exception("partial export");
        };
        Check(Error(() => Call(new JObject()), "partial export") && !Directory.Exists(directory), "partial file cleanup");
        Check(Error(() => Call(new JObject { ["view_id"] = 50 }), "non-template"), "unknown view");
        Check(Error(() => Call(new JObject { ["width"] = 1601 }), "1600") && Error(() => Call(new JObject { ["width"] = 0 }), "positive"), "width bounds");
        app.Withhold = true;
        Check(Error(() => Call(new JObject()), "did not start"), "export queue withdrawal");
        app.Delayed.Execute(app);
        Check(before.SetEquals(Directory.GetDirectories(tmp, "revit-bridge-*")), "no export dirs remain");
    }
}
