using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Utils;

namespace RevitMCPCommandSet.Commands.Views
{
    public sealed class ActivateViewCommand : ViewCommandBase
    {
        private const int CandidateLimit = 20;
        public override string CommandName => "activate_view_in_revit";

        public ActivateViewCommand(UIApplication uiApp) : base(uiApp) { }

        public override object Execute(JObject parameters, string requestId)
        {
            JToken nameToken = parameters?["name"];
            JToken idToken = parameters?["view_id"];
            string name = nameToken?.Type == JTokenType.String ? (string)nameToken : null;
            if (idToken == null && !string.IsNullOrWhiteSpace(name))
                return RunInRevit(app => Activate(app, name, null));
            if (nameToken == null && idToken?.Type == JTokenType.Integer
                && long.TryParse(idToken.ToString(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long id) && id > 0)
            {
                // RunInRevit wraps callback exceptions. Report a failed lookup to the caller as an argument error.
                return RunInRevit(app => Activate(app, null, id))
                    ?? throw new ArgumentException($"View id {id} was not found or cannot be opened.");
            }
            throw new ArgumentException("Give exactly one of name (a non-empty string) or view_id (a positive integer).");
        }

        private static JObject Activate(UIApplication app, string name, long? viewId)
        {
            UIDocument uiDoc = app.ActiveUIDocument ?? throw new InvalidOperationException("No active document.");
            Document doc = uiDoc.Document;
            if (doc.IsModifiable || doc.IsReadOnly)
                throw new InvalidOperationException("Finish the active edit or read-only operation before switching views.");

            View target = viewId.HasValue ? FindById(doc, viewId.Value) : FindByName(doc, name);
            if (target == null)
                return null;
            if (uiDoc.ActiveView?.Id != target.Id)
                uiDoc.ActiveView = target;
            View active = uiDoc.ActiveView;
            if (active?.Id != target.Id)
                throw new InvalidOperationException($"Revit did not activate '{name ?? target.Name}'.");
            return new JObject
            {
                ["view_id"] = active.Id.GetValue(),
                ["view_name"] = active.Name,
                ["view_type"] = active.ViewType.ToString()
            };
        }

        private static View FindById(Document doc, long id)
        {
            ElementId elementId;
            try { elementId = ElementIdCompat.FromLong(id); }
            catch (OverflowException) { return null; } // Pre-2024 ElementId can only represent Int32.
            return doc.GetElement(elementId) is View view && CanOpen(view) ? view : null;
        }

        private static View FindByName(Document doc, string name)
        {
            // Sheets can share a name. Let Revit filter both name parameters before
            // materializing candidates, then compare the public view name itself.
            using var byView = NameFilter(BuiltInParameter.VIEW_NAME, name);
            using var bySheet = NameFilter(BuiltInParameter.SHEET_NAME, name);
            using var either = new LogicalOrFilter(byView, bySheet);
            using var collector = new FilteredElementCollector(doc);
            var matches = collector.OfClass(typeof(View)).WherePasses(either).Cast<View>()
                .Where(v => CanOpen(v) && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))
                .Take(CandidateLimit + 1).ToList();
            if (matches.Count == 0)
            {
                using var all = new FilteredElementCollector(doc);
                var candidates = all.OfClass(typeof(View)).Cast<View>().Where(CanOpen).Take(CandidateLimit + 1).ToList();
                throw new ArgumentException($"View '{name}' was not found. Available views: {Describe(candidates)}");
            }
            if (matches.Count > 1)
                throw new ArgumentException($"Several views are named '{name}'. Matching views: {Describe(matches)}");

            return matches[0];
        }

        private static ElementParameterFilter NameFilter(BuiltInParameter parameter, string name)
        {
            var id = ElementIdCompat.FromInt((int)parameter);
#if REVIT2023_OR_GREATER
            // Revit 2023 introduced the case-insensitive two-argument CreateEqualsRule.
            using var rule = ParameterFilterRuleFactory.CreateEqualsRule(id, name);
#else
            using var rule = ParameterFilterRuleFactory.CreateEqualsRule(id, name, false);
#endif
            return new ElementParameterFilter(rule);
        }

        private static bool CanOpen(View view) => !view.IsTemplate && view.ViewType != ViewType.Internal
            && view.ViewType != ViewType.ProjectBrowser && view.ViewType != ViewType.SystemBrowser
            && view.ViewType != ViewType.Undefined;

        private static string Describe(List<View> views)
        {
            if (views.Count == 0)
                return "(none)";
            var names = views.Take(CandidateLimit).Select(v => $"{v.Name} ({v.ViewType}, id {v.Id.GetValue()})");
            return string.Join(", ", names) + (views.Count > CandidateLimit ? ", ..." : "");
        }
    }
}
