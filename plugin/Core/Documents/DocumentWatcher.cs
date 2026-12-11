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
        private volatile string _eventError;
        private readonly UIApplication _ui;
        private readonly string _watchId = Guid.NewGuid().ToString("N");
        private readonly DocumentSequences _sequences = new();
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
                app.DocumentOpened += OpenedOrCreated;
                _unsubscribe.Push(() => app.DocumentOpened -= OpenedOrCreated);
                app.DocumentCreated += OpenedOrCreated;
                _unsubscribe.Push(() => app.DocumentCreated -= OpenedOrCreated);
                app.DocumentClosing += Closing;
                _unsubscribe.Push(() => app.DocumentClosing -= Closing);
                app.DocumentClosed += Closed;
                _unsubscribe.Push(() => app.DocumentClosed -= Closed);
                app.DocumentChanged += Changed;
                _unsubscribe.Push(() => app.DocumentChanged -= Changed);
                app.DocumentSynchronizedWithCentral += ExternalChange;
                _unsubscribe.Push(() => app.DocumentSynchronizedWithCentral -= ExternalChange);
#if REVIT2021_OR_GREATER
                // Application.DocumentReloadedLatest was introduced in Revit 2021.
                app.DocumentReloadedLatest += ExternalChange;
                _unsubscribe.Push(() => app.DocumentReloadedLatest -= ExternalChange);
#endif
                app.FamilyLoadedIntoDocument += ExternalChange;
                _unsubscribe.Push(() => app.FamilyLoadedIntoDocument -= ExternalChange);
                app.LinkedResourceOpened += ExternalChange;
                _unsubscribe.Push(() => app.LinkedResourceOpened -= ExternalChange);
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
                Guard(RefreshActive);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal JObject Read(long? since)
        {
            if (_eventError is string error)
                throw new InvalidOperationException("Could not read document state: " + error);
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
                log = new DocumentChangeLog(_watchId, key.ToString(CultureInfo.InvariantCulture), HasSelectionEvent, _sequences);
                _documents.Add(key, log);
            }
            return log;
        }

        private void Activate(View view)
        {
            _active = view == null ? null : UpdateHeader(view.Document, view);
            _eventError = null;
        }

        private void RefreshActive() => Activate(_ui.ActiveUIDocument?.ActiveView);

        private DocumentChangeLog UpdateHeader(Document doc, View view = null, bool savedAs = false)
        {
            var log = For(doc);
            try
            {
                log.SetHeader(doc.Title, doc.PathName, view == null ? null : ElementIdValue.Read(view.Id),
                    doc.IsModifiable, savedAs);
            }
            catch (Exception)
            {
                log.Append(DocumentChange.Unreadable());
                // An inactive Save As cannot invalidate the active document's header.
                // Activation will read this document's title and path again.
                if (view != null || log == _active) throw;
            }
            return log;
        }

        private void AppendUnreadableToAllDocuments()
        {
            foreach (var log in _documents.Values)
                log.Append(DocumentChange.Unreadable());
        }

        private void Guard(Action callback)
        {
            if (_disposed) return;
            try
            {
                // The failed event may belong to any tracked document. Record the gap
                // before the next callback appends a change or clears the error on activation.
                if (_eventError != null) AppendUnreadableToAllDocuments();
                callback();
                // An earlier callback could not identify the document or sample the
                // active header. Recover in API context before serving that header.
                if (_eventError != null) RefreshActive();
            }
            catch (Exception ex) { _eventError = ex.Message; }
        }

        private void OpenedOrCreated(object sender, RevitAPIPostDocEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded && e.Document is Document doc) For(doc);
        });

        private void ExternalChange(object sender, RevitAPIPostDocEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded && e.Document is Document doc)
                For(doc).Append(DocumentChange.Unreadable());
        });

        private void Closing(object sender, DocumentClosingEventArgs e) => Guard(() =>
        {
            if (e.Document is not Document doc) return;
            int key = doc.GetHashCode();
            try { _closing[e.DocumentId] = key; }
            catch (Exception) { For(doc).Append(DocumentChange.Unreadable()); }
        });

        private void Closed(object sender, DocumentClosedEventArgs e) => Guard(() =>
        {
            if (!_closing.TryGetValue(e.DocumentId, out int key)) return;
            _closing.Remove(e.DocumentId);
            if (!_documents.TryGetValue(key, out var log)) return;
            RevitAPIEventStatus status;
            try { status = e.Status; }
            catch (Exception) { log.Append(DocumentChange.Unreadable()); return; }
            if (status != RevitAPIEventStatus.Succeeded) return;
            if (_active == log) _active = null;
            _documents.Remove(key);
        });

        private void Activated(object sender, ViewActivatedEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded) Activate(e.CurrentActiveView);
        });

        private void Saved(object sender, DocumentSavedEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded && e.Document is Document doc) UpdateHeader(doc);
        });

        private void SavedAs(object sender, DocumentSavedAsEventArgs e) => Guard(() =>
        {
            if (e.Status == RevitAPIEventStatus.Succeeded && e.Document is Document doc) UpdateHeader(doc, savedAs: true);
        });

#if REVIT2023_OR_GREATER
        // SelectionChangedEventArgs.GetDocument (Revit 2023).
        private void Selected(object sender, SelectionChangedEventArgs e) =>
            Guard(() => { if (e.GetDocument() is Document doc) For(doc).SelectionChanged(); });
#endif

        private void Changed(object sender, DocumentChangedEventArgs e) => Guard(() =>
        {
            var doc = e.GetDocument();
            if (doc == null)
            {
                AppendUnreadableToAllDocuments();
                return;
            }
            var log = For(doc);
            try
            {
                var change = DocumentChange.Capture(e.GetAddedElementIds(), e.GetModifiedElementIds(),
                    e.GetDeletedElementIds(), e.GetTransactionNames(), ElementIdValue.Read);
                log.Append(change, doc.IsModifiable);
            }
            catch (Exception)
            {
                // Recovery only uses cached data: even IsModifiable may be unreadable.
                log.Append(DocumentChange.Unreadable());
            }
        });

        public void Dispose()
        {
            _disposed = true;
            _active = null;
            _eventError = null;
            _documents.Clear();
            _closing.Clear();
            while (_unsubscribe.Count != 0)
            {
                try { _unsubscribe.Pop()(); }
                catch (Exception ex) { _eventError = ex.Message; }
            }
        }
    }
}
