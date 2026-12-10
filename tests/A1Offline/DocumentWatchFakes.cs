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
    public class DocumentOpenedEventArgs : DocumentEventArgs { }
    public class DocumentCreatedEventArgs : DocumentEventArgs { }
    public class DocumentSavedEventArgs : DocumentEventArgs { }
    public class DocumentSavedAsEventArgs : DocumentEventArgs { }
    public class DocumentClosingEventArgs : DocumentEventArgs { }
    public class DocumentClosedEventArgs : DocumentEventArgs { }
    public class DocumentChangedEventArgs : DocumentEventArgs
    {
        public bool FailIds;
        public Document GetDocument() => Document;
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
        public event EventHandler<DocumentSavedEventArgs> DocumentSaved;
        public event EventHandler<DocumentSavedAsEventArgs> DocumentSavedAs;

        public void Open(Document doc) => DocumentOpened?.Invoke(this, new() { Document = doc });
        public void Create(Document doc) => DocumentCreated?.Invoke(this, new() { Document = doc });
        public void Change(Document doc, bool failIds = false) =>
            DocumentChanged?.Invoke(this, new() { Document = doc, FailIds = failIds });
        public void Save(Document doc) => DocumentSaved?.Invoke(this, new() { Document = doc });
        public void SaveAs(Document doc) => DocumentSavedAs?.Invoke(this, new() { Document = doc });
        public void Close(Document doc, RevitAPIEventStatus status)
        {
            DocumentClosing?.Invoke(this, new() { Document = doc, DocumentId = 17 });
            DocumentClosed?.Invoke(this, new() { DocumentId = 17, Status = status });
        }
        public bool HasSubscribers => DocumentOpened != null || DocumentCreated != null || DocumentClosing != null
            || DocumentClosed != null || DocumentChanged != null || DocumentSaved != null || DocumentSavedAs != null;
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
        public void Select() => SelectionChanged?.Invoke(this, new() { Document = ActiveUIDocument.Document });
        public bool HasSubscribers => ViewActivated != null || SelectionChanged != null || Application.HasSubscribers;
    }
}
