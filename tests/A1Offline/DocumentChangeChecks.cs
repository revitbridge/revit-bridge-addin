using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Commands.Documents;
using revit_mcp_plugin.Core.Documents;
using static Program;

internal static class DocumentChangeChecks
{
    internal static void Run()
    {
        var older = new DocumentChangeLog("w", "d", false, new DocumentSequences());
        older.SelectionChanged();
        Check(older.Read(null)["selection_seq"].Type == JTokenType.Null, "pre-2023 selection_seq stays null");

        var ui = new UIApplication();
        var app = ui.Application;
        using var watcher = new DocumentWatcher(ui);
        var state = new GetDocumentStateCommand(watcher.Read);
        var changes = new GetDocumentChangesCommand(watcher.Read);
        JObject State() => (JObject)state.Execute(null, "s");
        JObject Changes(long since) => (JObject)changes.Execute(new JObject { ["since_seq"] = since }, "c");
        Check(Error(() => State(), "No active document.") && Error(() => Changes(0), "No active document."),
            "both native commands use the no-document error");
        Check(Error(() => changes.Execute(null, "c"), "since_seq"), "require since_seq");
        foreach (var bad in new JToken[] { null, false, 1.0, "0", JToken.Parse("9223372036854775808") })
            Check(Error(() => changes.Execute(new JObject { ["since_seq"] = bad }, "c"), "since_seq"),
                "reject non-int64 cursor " + bad);

        var a = Model();
        var b = Model(new ReusedKeyDocument());
        app.Create(a.Document);
        app.Open(b.Document);
        ui.Activate(a);
        var first = State();
        string[] keys = ["watch_id", "document_id", "title", "path_hash", "change_seq", "selection_seq",
            "active_view_id", "is_modifiable", "oldest_seq"];
        Check(first.Count == keys.Length && keys.All(k => first.ContainsKey(k)) &&
            Guid.TryParse((string)first["watch_id"], out _) && (string)first["title"] == "Twin" &&
            (string)first["path_hash"] == "" && (long)first["active_view_id"] == 4294967300 &&
            !(bool)first["is_modifiable"] && (long)first["change_seq"] == 0 && (long)first["selection_seq"] == 0 &&
            (long)first["oldest_seq"] == 1, "exact initial state for an unsaved document");
        var empty = Changes(0);
        Check(empty.Count == keys.Length + 2 && keys.All(k => JToken.DeepEquals(empty[k], first[k])) &&
            (bool)empty["complete"] && !empty["changes"].Any(), "changes include the identical state header");
        ui.Select();
        Check((long)State()["selection_seq"] == 1 && (long)State()["change_seq"] == 0, "selection alone advances its counter");

        ui.Activate(b);
        long seedB = (long)State()["change_seq"];
        ui.Activate(a);
        app.Change(b.Document);
        Check((long)State()["change_seq"] == 0, "editing an inactive document leaves the active log alone");
        ui.Activate(b);
        var delta = Changes(seedB);
        var row = (JObject)delta["changes"].Single();
        Check((string)delta["document_id"] != (string)first["document_id"] &&
            seedB > 0 && (long)delta["selection_seq"] == 0 && (long)delta["change_seq"] == seedB + 1, "same-title documents have independent identities and counters");
        Check(row.Count == 6 && (long)row["seq"] == seedB + 1 && row["added"].Values<long>().SequenceEqual([4294967297]) &&
            row["modified"].Values<long>().SequenceEqual([42L]) && row["deleted"].Values<long>().SequenceEqual([16L]) &&
            row["transactions"].Values<string>().SequenceEqual(["Edit"]) && !(bool)row["truncated"], "exact event fields and 64-bit IDs");
        var beforeSaveAs = State();
        b.Document.Title = "Plan";
        b.Document.PathName = "C:/models/Plan.rvt";
        app.SaveAs(b.Document, RevitAPIEventStatus.Cancelled);
        app.SaveAs(b.Document, RevitAPIEventStatus.Failed);
        Check(JToken.DeepEquals(State(), beforeSaveAs), "failed or cancelled Save As preserves the header and cursor");
        app.SaveAs(b.Document);
        Check((string)State()["title"] == "Plan" && (string)State()["path_hash"] ==
            "92f772cc0cdd68e55cae55329494cc170057b614a9afb5f54c386c159b177595", "Save As updates the title and full-path hash");
        Check((bool)Changes(seedB + 1)["changes"].Single()["truncated"], "successful Save As invalidates the old cursor");
        app.Save(b.Document);
        Check((long)State()["change_seq"] == seedB + 2, "ordinary Save keeps the cursor");
        b.Document.IsModifiable = true;
        app.Change(b.Document);
        Check((bool)State()["is_modifiable"], "model state sampled on change");

        app.Close(b.Document, RevitAPIEventStatus.Cancelled);
        long cursor = (long)State()["change_seq"];
        Check(cursor == seedB + 3 && Changes(seedB)["changes"].Count() == 3, "cancelled close preserves history");
        app.Change(b.Document, failIds: true);
        app.Change(b.Document);
        var recovered = Changes(cursor);
        Check((long)recovered["change_seq"] == cursor + 2 && (bool)recovered["changes"][0]["truncated"] &&
            !(bool)recovered["changes"][1]["truncated"], "unreadable event advances once and subsequent changes are readable");
        app.Close(b.Document, RevitAPIEventStatus.Succeeded);
        Check(Error(() => State(), "No active document."), "successful close clears the active log");
        var reopened = Model(new ReusedKeyDocument());
        app.Open(reopened.Document);
        ui.Activate(reopened);
        long closedSeq = (long)recovered["change_seq"];
        var reopenedState = Changes(closedSeq);
        Check(JToken.DeepEquals(reopenedState["watch_id"], delta["watch_id"]) &&
            JToken.DeepEquals(reopenedState["document_id"], delta["document_id"]) &&
            (long)reopenedState["change_seq"] > closedSeq && !(bool)reopenedState["complete"] &&
            !reopenedState["changes"].Any(), "reused document hash starts past the closed log and rejects its cursor");
        app.Change(reopened.Document);
        app.Close(reopened.Document, RevitAPIEventStatus.Succeeded);
        ui.Activate(a);
        Check((long)State()["selection_seq"] == 1, "switching back preserves the selection counter");
        watcher.Dispose();
        Check(!ui.HasSubscribers && Error(() => State(), "No active document."), "stop removes every subscription and active state");
        using var next = new DocumentWatcher(ui);
        Check(Error(() => State(), "No active document."), "old command cannot read the next watcher");
        state = new GetDocumentStateCommand(next.Read);
        var restarted = State();
        Check((string)restarted["watch_id"] != (string)first["watch_id"] &&
            (string)restarted["document_id"] == (string)first["document_id"] && (long)restarted["selection_seq"] == 0,
            "restart seeds the already active document with a fresh watch");
        CheckRing();
        CheckExternalChanges();
        CheckEventFailures();
    }

    private sealed class ReusedKeyDocument : Document
    {
        public override int GetHashCode() => 73426;
    }

    private static UIDocument Model(Document doc = null)
    {
        doc ??= new Document();
        doc.Title = "Twin";
        doc.PathName = "";
        return new UIDocument { Document = doc, ActiveView = new View { Document = doc, Id = new(4294967300) } };
    }

    private static void CheckExternalChanges()
    {
        var ui = new UIApplication();
        using var watcher = new DocumentWatcher(ui);
        var app = ui.Application;
        var a = Model();
        var b = Model();
        ui.Activate(b);
        long cursor = (long)watcher.Read(null)["change_seq"];
        ui.Activate(a);
        long other = (long)watcher.Read(null)["change_seq"];
        Action<Document, RevitAPIEventStatus>[] events = [app.ReloadLatest, app.Synchronize, app.LoadFamily, app.OpenLink, app.SaveAs];
        foreach (var raise in events)
        {
            raise(b.Document, RevitAPIEventStatus.Failed);
            raise(b.Document, RevitAPIEventStatus.Cancelled);
            raise(b.Document, RevitAPIEventStatus.Succeeded);
            Check((long)watcher.Read(null)["change_seq"] == other, raise.Method.Name + " targets the event document");
            ui.Activate(b);
            var result = watcher.Read(cursor);
            var entry = result["changes"].Single();
            Check((bool)result["complete"] && (long)entry["seq"] == ++cursor && (bool)entry["truncated"] &&
                new[] { "added", "modified", "deleted", "transactions" }.All(k => !entry[k].Any()),
                raise.Method.Name + " invalidates exactly once, only on success");
            ui.Activate(a);
        }
    }

    private sealed class UnreadableDocument : Document
    {
        internal bool FailRead;
        public override bool IsModifiable
        {
            get => FailRead ? throw new InvalidOperationException("document is busy") : base.IsModifiable;
            set => base.IsModifiable = value;
        }
    }

    private static void CheckEventFailures()
    {
        var ui = new UIApplication();
        var doc = new UnreadableDocument();
        var active = Model(doc);
        ui.Activate(active);
        using var watcher = new DocumentWatcher(ui);
        var before = watcher.Read(null);
        ui.Select(null);
        Check(JToken.DeepEquals(watcher.Read(null), before), "selection without a document leaves the active log alone");
        doc.FailRead = true;
        ui.Application.Change(doc);
        var failed = watcher.Read((long)before["change_seq"]);
        Check((bool)failed["changes"].Single()["truncated"], "a known document gets an unreadable entry even when IsModifiable throws");
        doc.FailRead = false;

        var other = Model();
        ui.Activate(other);
        long otherCursor = (long)watcher.Read(null)["change_seq"];
        long cursor = (long)failed["change_seq"];
        Check(otherCursor > cursor, "a fresh document starts above all live document cursors");
        ui.Application.Change(null);
        var activeGap = watcher.Read(otherCursor);
        Check((long)activeGap["change_seq"] == otherCursor + 1 && (bool)activeGap["changes"].Single()["truncated"],
            "a null-document change advances the active cursor once with a truncated entry");
        ui.Activate(active);
        var inactiveGap = watcher.Read(cursor);
        Check((long)inactiveGap["change_seq"] == cursor + 1 && (bool)inactiveGap["changes"].Single()["truncated"],
            "the same null-document change advances the inactive cursor once with a truncated entry");

        otherCursor = (long)activeGap["change_seq"];
        cursor = (long)inactiveGap["change_seq"];
        ui.Application.Change(null, failDocument: true);
        Check(Error(() => watcher.Read(null), "document unavailable"), "an unidentifiable event failure uses the existing command error");
        ui.Application.Change(doc);
        var recovered = watcher.Read(cursor);
        long prior = (long)recovered["change_seq"];
        Check(prior == cursor + 2 && (bool)recovered["changes"][0]["truncated"] && !(bool)recovered["changes"][1]["truncated"],
            "the active cursor records the unidentified change before the next readable change");
        ui.Activate(other);
        var otherChanges = watcher.Read(otherCursor);
        Check((long)otherChanges["change_seq"] == otherCursor + 1 && (bool)otherChanges["changes"].Single()["truncated"],
            "the unidentified change also advances the inactive document's cursor");
        var otherState = watcher.Read(null);
        doc.FailRead = true;
        ui.Application.SaveAs(doc);
        Check(JToken.DeepEquals(otherState, watcher.Read(null)), "an inactive header failure leaves the active document readable");
        doc.FailRead = false;
        ui.Activate(active);
        Check((bool)watcher.Read(prior)["changes"].Single()["truncated"], "a failed header read invalidates its own document once");

        ui.Application.Change(null, failDocument: true);
        ui.Activate(other);
        Check((bool)watcher.Read((long)otherState["change_seq"])["changes"].Single()["truncated"],
            "view activation preserves the unidentified change when it clears the event error");
    }

    private static void CheckRing()
    {
        var log = new DocumentChangeLog("w", "d", true, new DocumentSequences());
        long[] ids = Enumerable.Range(0, 2001).Select(i => (long)i).ToArray();
        int copies = 0;
        long Count(long id) { copies++; return id; }
        var cut = DocumentChange.Capture(ids[..1999], ids[..1], ids, new[] { "one", "two" }, Count);
        Check(cut.Added.Length == 1999 && cut.Modified.Length == 1 && cut.Deleted.Length == 0 && cut.Truncated &&
            copies == 2000 && cut.Transactions.SequenceEqual(["one", "two"]), "one shared ID budget, no conversion of discarded IDs");
        var exact = DocumentChange.Capture(ids[..1000], ids[..999], ids[..1], Array.Empty<string>(), id => id);
        Check(!exact.Truncated && exact.Deleted.Length == 1, "exactly 2000 IDs fit");
        var oneList = DocumentChange.Capture(ids, new long[1], new long[1], Array.Empty<string>(), id => id);
        Check(oneList.Truncated && oneList.Added.SequenceEqual(ids[..2000]) && oneList.Modified.Length == 0,
            "oversized first list is cut");
        DocumentChange Names(IEnumerable<string> names) => DocumentChange.Capture(Array.Empty<long>(), [], [], names, id => id);
        string maxName = new string('x', 240);
        var exactNames = Names(Enumerable.Repeat(maxName, 50));
        Check(!exactNames.Truncated && exactNames.Transactions.SequenceEqual(Enumerable.Repeat(maxName, 50)),
            "exactly 50 names of 240 characters fit");
        var many = Names(Enumerable.Range(1, 52).Select(i =>
            i > 51 ? throw new InvalidOperationException("Enumerated discarded names") : i.ToString()));
        Check(many.Truncated && many.Transactions.Length == 50 && many.Transactions.Last() == "50",
            "stops after detecting the first excess transaction name");
        var longNames = Names([maxName + "!", maxName.Substring(1) + char.ConvertFromUtf32(0x1F600)]);
        Check(longNames.Truncated && longNames.Transactions.SequenceEqual([maxName, maxName.Substring(1)]),
            "long names are capped without splitting surrogate pairs");
        log.Append(cut, false);
        Check((bool)log.Read(0)["complete"] && (bool)log.Read(0)["changes"][0]["truncated"], "event truncation is independent of cursor coverage");
        for (int n = 2; n <= 503; n++)
            log.Append(DocumentChange.Capture(Array.Empty<long>(), Array.Empty<long>(), Array.Empty<long>(), new[] { n.ToString() }, id => id), false);
        var stale = log.Read(long.MinValue);
        Check(!(bool)stale["complete"] && (long)stale["oldest_seq"] == 4 &&
            stale["changes"].Select(e => (int)e["seq"]).SequenceEqual(Enumerable.Range(4, 500)), "stale cursor returns exactly the last 500 events in order");
        Check((bool)log.Read(3)["complete"] && !(bool)log.Read(2)["complete"], "oldest_seq minus one is still complete");
        Check((long)log.Read(502)["changes"].Single()["seq"] == 503, "since_seq is exclusive");
        Check(new[] { 503L, long.MaxValue }.All(n => (bool)log.Read(n)["complete"] && !log.Read(n)["changes"].Any()),
            "current and future cursors return complete empty lists");

        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 1200; i++) log.Append(new DocumentChange(), false);
        });
        bool consistent = true;
        do
        {
            var reply = log.Read(0);
            consistent &= (long)reply["changes"].First["seq"] == (long)reply["oldest_seq"] &&
                (long)reply["changes"].Last["seq"] == (long)reply["change_seq"] && reply["changes"].Count() == 500;
        } while (!writer.IsCompleted);
        writer.GetAwaiter().GetResult();
        Check(consistent, "concurrent reads keep the header and retained entries at the same sequence");
    }
}
