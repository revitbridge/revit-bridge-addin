using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Newtonsoft.Json.Linq;
using RevitMCPCommandSet.Utils;

namespace revit_mcp_plugin.Core.Documents
{
    // Constructed once by the plugin in API context, independently of command discovery.
    // Only the UI thread accesses the Revit objects and the two dictionaries.
    internal sealed class DocumentWatcher : IDisposable
    {
        private volatile DocumentChangeLog _active;
        private volatile string _error;
        private readonly UIApplication _ui;
        private readonly string _watchId = Guid.NewGuid().ToString("N");
        private readonly Dictionary<int, DocumentChangeLog> _documents = new();
        private readonly Dictionary<int, int> _closing = new();
        private readonly Stack<Action> _unsubscribe = new();
        private bool _disposed;

#if REVIT2023_OR_GREATER
        // UIApplication.SelectionChanged was introduced in Revit 2023.
        private const bool HasSelectionEvent = true;
#else
        private const bool HasSelectionEvent = false;
#endif

        public DocumentWatcher(UIApplication ui)
        {
            _ui = ui;
            var app = ui.Application;
            try
            {
                app.DocumentOpened += Opened;
                _unsubscribe.Push(() => app.DocumentOpened -= Opened);
                app.DocumentCreated += Created;
                _unsubscribe.Push(() => app.DocumentCreated -= Created);
                app.DocumentClosing += Closing;
                _unsubscribe.Push(() => app.DocumentClosing -= Closing);
                app.DocumentClosed += Closed;
                _unsubscribe.Push(() => app.DocumentClosed -= Closed);
                app.DocumentChanged += Changed;
                _unsubscribe.Push(() => app.DocumentChanged -= Changed);
                app.DocumentSaved += Saved;
                _unsubscribe.Push(() => app.DocumentSaved -= Saved);
                app.DocumentSavedAs += SavedAs;
                _unsubscribe.Push(() => app.DocumentSavedAs -= SavedAs);
                ui.ViewActivated += Activated;
                _unsubscribe.Push(() => ui.ViewActivated -= Activated);
#if REVIT2023_OR_GREATER
                // UIApplication.SelectionChanged (Revit 2023).
                ui.SelectionChanged += Selected;
                _unsubscribe.Push(() => ui.SelectionChanged -= Selected);
#endif
                RefreshActive();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal JObject Read(long? since)
        {
            if (_error is string error)
                throw new InvalidOperationException("Restart the document watcher: " + error);
            var log = _active ?? throw new InvalidOperationException("No active document.");
            return log.Read(since);
        }

        private DocumentChangeLog For(Document doc)
        {
            // Revit assigns this key on open/create and shares it across managed wrappers.
            // It also identifies the document in the bridge's existing selection commands.
            int key = doc.GetHashCode();
            if (!_documents.TryGetValue(key, out var log))
            {
                log = new DocumentChangeLog(_watchId, key.ToString(CultureInfo.InvariantCulture), HasSelectionEvent);
                _documents.Add(key, log);
            }
            return log;
        }

        private void Activate(View view)
        {
            if (view == null) { _active = null; return; }
            var doc = view.Document;
            var log = For(doc);
            log.SetHeader(doc.Title, doc.PathName, ElementIdValue.Read(view.Id), doc.IsModifiable);
            _active = log;
        }

        private void RefreshActive() => Activate(_ui.ActiveUIDocument?.ActiveView);

        private void Guard(Action callback)
        {
            if (_disposed) return;
            try { callback(); }
            catch (Exception ex) { _error = ex.Message; }
        }

        private void Opened(object sender, DocumentOpenedEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded) For(e.Document);
        });

        private void Created(object sender, DocumentCreatedEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded) For(e.Document);
        });

        private void Closing(object sender, DocumentClosingEventArgs e) =>
            Guard(() => _closing[e.DocumentId] = e.Document.GetHashCode());

        private void Closed(object sender, DocumentClosedEventArgs e) => Guard(() =>
        {
            if (!_closing.TryGetValue(e.DocumentId, out int key)) return;
            _closing.Remove(e.DocumentId);
            if (e.Status != RevitAPIEventStatus.Succeeded) return;
            if (_documents.TryGetValue(key, out var log) && _active == log)
                _active = null;
            _documents.Remove(key);
        });

        private void Activated(object sender, ViewActivatedEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded) Activate(e.CurrentActiveView);
        });

        private void Saved(object sender, DocumentSavedEventArgs e) => Guard(RefreshActive);
        private void SavedAs(object sender, DocumentSavedAsEventArgs e) => Guard(RefreshActive);

#if REVIT2023_OR_GREATER
        // SelectionChangedEventArgs.GetDocument (Revit 2023).
        private void Selected(object sender, SelectionChangedEventArgs e) =>
            Guard(() => For(e.GetDocument()).SelectionChanged());
#endif

        private void Changed(object sender, DocumentChangedEventArgs e) => Guard(() =>
        {
            var doc = e.GetDocument();
            var log = For(doc);
            DocumentChange change;
            try
            {
                change = DocumentChange.Capture(e.GetAddedElementIds(), e.GetModifiedElementIds(),
                    e.GetDeletedElementIds(), e.GetTransactionNames(), ElementIdValue.Read);
            }
            catch (Exception)
            {
                // A consumer must still invalidate its cache if Revit cannot supply IDs.
                change = DocumentChange.Unreadable();
            }
            log.Append(change, doc.IsModifiable);
        });

        public void Dispose()
        {
            _disposed = true;
            _active = null;
            _documents.Clear();
            _closing.Clear();
            while (_unsubscribe.Count != 0)
            {
                try { _unsubscribe.Pop()(); }
                catch (Exception ex) { _error = ex.Message; }
            }
        }
    }
}
