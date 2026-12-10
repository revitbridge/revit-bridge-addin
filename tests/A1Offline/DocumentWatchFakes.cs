using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI.Events;

namespace Autodesk.Revit.DB.Events
{
    public enum RevitAPIEventStatus { Succeeded, Cancelled, Failed }
    public class DocumentEventArgs : EventArgs
    {
        public RevitAPIEventStatus Status;
        public Document Document;
        public int DocumentId;
    }
    public class RevitAPIPostDocEventArgs : DocumentEventArgs { }
    public class DocumentOpenedEventArgs : RevitAPIPostDocEventArgs { }
    public class DocumentCreatedEventArgs : RevitAPIPostDocEventArgs { }
    public class DocumentSavedEventArgs : RevitAPIPostDocEventArgs { }
    public class DocumentSavedAsEventArgs : RevitAPIPostDocEventArgs { }
    public class DocumentReloadedLatestEventArgs : RevitAPIPostDocEventArgs { }
    public class DocumentSynchronizedWithCentralEventArgs : RevitAPIPostDocEventArgs { }
    public class FamilyLoadedIntoDocumentEventArgs : RevitAPIPostDocEventArgs { }
    public class LinkedResourceOpenedEventArgs : RevitAPIPostDocEventArgs { }
    public class DocumentClosingEventArgs : DocumentEventArgs { }
    public class DocumentClosedEventArgs : DocumentEventArgs { }
    public class DocumentChangedEventArgs : DocumentEventArgs
    {
        public bool FailIds, FailDocument;
        public Document GetDocument() => FailDocument ? throw new InvalidOperationException("document unavailable") : Document;
        public ICollection<ElementId> GetAddedElementIds() =>
            FailIds ? throw new InvalidOperationException("IDs unavailable") : [new(4294967297)];
        public ICollection<ElementId> GetModifiedElementIds() => [new(42)];
        public ICollection<ElementId> GetDeletedElementIds() => [new(16)];
        public IEnumerable<string> GetTransactionNames() => ["Edit"];
    }
}

namespace Autodesk.Revit.UI.Events
{
    public class ViewActivatedEventArgs : DocumentEventArgs
    {
        public View CurrentActiveView;
    }
    public class SelectionChangedEventArgs : DocumentEventArgs
    {
        public Document GetDocument() => Document;
    }
}

namespace Autodesk.Revit.UI
{
    public partial class VendorApp
    {
        public event EventHandler<DocumentOpenedEventArgs> DocumentOpened;
        public event EventHandler<DocumentCreatedEventArgs> DocumentCreated;
        public event EventHandler<DocumentClosingEventArgs> DocumentClosing;
        public event EventHandler<DocumentClosedEventArgs> DocumentClosed;
        public event EventHandler<DocumentChangedEventArgs> DocumentChanged;
        public event EventHandler<DocumentReloadedLatestEventArgs> DocumentReloadedLatest;
        public event EventHandler<DocumentSynchronizedWithCentralEventArgs> DocumentSynchronizedWithCentral;
        public event EventHandler<FamilyLoadedIntoDocumentEventArgs> FamilyLoadedIntoDocument;
        public event EventHandler<LinkedResourceOpenedEventArgs> LinkedResourceOpened;
        public event EventHandler<DocumentSavedEventArgs> DocumentSaved;
        public event EventHandler<DocumentSavedAsEventArgs> DocumentSavedAs;

        public void Open(Document doc) => DocumentOpened?.Invoke(this, new() { Document = doc });
        public void Create(Document doc) => DocumentCreated?.Invoke(this, new() { Document = doc });
        public void Change(Document doc, bool failIds = false, bool failDocument = false) =>
            DocumentChanged?.Invoke(this, new() { Document = doc, FailIds = failIds, FailDocument = failDocument });
        public void ReloadLatest(Document doc, RevitAPIEventStatus status) =>
            DocumentReloadedLatest?.Invoke(this, new() { Document = doc, Status = status });
        public void Synchronize(Document doc, RevitAPIEventStatus status) =>
            DocumentSynchronizedWithCentral?.Invoke(this, new() { Document = doc, Status = status });
        public void LoadFamily(Document doc, RevitAPIEventStatus status) =>
            FamilyLoadedIntoDocument?.Invoke(this, new() { Document = doc, Status = status });
        public void OpenLink(Document doc, RevitAPIEventStatus status) =>
            LinkedResourceOpened?.Invoke(this, new() { Document = doc, Status = status });
        public void Save(Document doc) => DocumentSaved?.Invoke(this, new() { Document = doc });
        public void SaveAs(Document doc, RevitAPIEventStatus status = RevitAPIEventStatus.Succeeded) =>
            DocumentSavedAs?.Invoke(this, new() { Document = doc, Status = status });
        public void Close(Document doc, RevitAPIEventStatus status)
        {
            DocumentClosing?.Invoke(this, new() { Document = doc, DocumentId = 17 });
            DocumentClosed?.Invoke(this, new() { DocumentId = 17, Status = status });
        }
        public bool HasSubscribers => DocumentOpened != null || DocumentCreated != null || DocumentClosing != null
            || DocumentClosed != null || DocumentChanged != null || DocumentSaved != null || DocumentSavedAs != null
            || DocumentReloadedLatest != null || DocumentSynchronizedWithCentral != null
            || FamilyLoadedIntoDocument != null || LinkedResourceOpened != null;
    }

    public partial class UIApplication
    {
        public event EventHandler<ViewActivatedEventArgs> ViewActivated;
        public event EventHandler<SelectionChangedEventArgs> SelectionChanged;

        public void Activate(UIDocument doc)
        {
            ActiveUIDocument = doc;
            ViewActivated?.Invoke(this, new() { CurrentActiveView = doc.ActiveView });
        }
        public void Select() => Select(ActiveUIDocument.Document);
        public void Select(Document doc) => SelectionChanged?.Invoke(this, new() { Document = doc });
        public bool HasSubscribers => ViewActivated != null || SelectionChanged != null || Application.HasSubscribers;
    }
}
