using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace revit_mcp_plugin.Core.Documents
{
    // Revit writes from its event thread. Socket readers take a consistent snapshot of
    // the header and immutable entries, then serialize outside the lock.
    internal sealed class DocumentChangeLog(string watchId, string documentId, bool hasSelectionEvent)
    {
        private const int Capacity = 500;
        private readonly Queue<DocumentChange> _events = new(Capacity);
        private long _sequence;
        private long? _selection = hasSelectionEvent ? 0L : null;
        private string _title, _path;
        private Lazy<string> _pathHash;
        private long _view;
        private bool _modifiable;

        internal void SetHeader(string title, string path, long view, bool modifiable)
        {
            lock (_events)
            {
                if (path != _path)
                {
                    _path = path;
                    _pathHash = string.IsNullOrEmpty(path) ? null : new Lazy<string>(() => HashPath(path));
                }
                (_title, _view, _modifiable) = (title, view, modifiable);
            }
        }

        internal void SelectionChanged()
        {
            lock (_events)
                _selection++;
        }

        internal void Append(DocumentChange change, bool modifiable)
        {
            lock (_events)
            {
                if (_events.Count == Capacity)
                    _events.Dequeue();
                change.Sequence = ++_sequence;
                _events.Enqueue(change);
                _modifiable = modifiable;
            }
        }

        internal JObject Read(long? since)
        {
            JObject header;
            Lazy<string> pathHash;
            DocumentChange[] entries = null;
            lock (_events)
            {
                long oldest = _sequence - _events.Count + 1;
                pathHash = _pathHash;
                header = new JObject
                {
                    ["watch_id"] = watchId,
                    ["document_id"] = documentId,
                    ["title"] = _title,
                    ["change_seq"] = _sequence,
                    ["selection_seq"] = _selection,
                    ["active_view_id"] = _view,
                    ["is_modifiable"] = _modifiable,
                    ["oldest_seq"] = oldest
                };
                if (since.HasValue)
                {
                    header["complete"] = since.Value >= oldest - 1;
                    entries = since.Value >= _sequence ? Array.Empty<DocumentChange>()
                        : _events.Where(e => e.Sequence > since.Value).ToArray();
                }
            }
            header["path_hash"] = pathHash?.Value ?? "";
            if (entries != null)
                header["changes"] = JArray.FromObject(entries);
            return header;
        }

        private static string HashPath(string path)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path))).Replace("-", "").ToLowerInvariant();
        }
    }

    internal sealed class DocumentChange
    {
        private const int MaxIds = 2000;

        [Newtonsoft.Json.JsonProperty("seq")]
        public long Sequence { get; internal set; }
        [Newtonsoft.Json.JsonProperty("added")]
        public long[] Added { get; private set; } = [];
        [Newtonsoft.Json.JsonProperty("modified")]
        public long[] Modified { get; private set; } = [];
        [Newtonsoft.Json.JsonProperty("deleted")]
        public long[] Deleted { get; private set; } = [];
        [Newtonsoft.Json.JsonProperty("transactions")]
        public string[] Transactions { get; private set; } = [];
        [Newtonsoft.Json.JsonProperty("truncated")]
        public bool Truncated { get; private set; }

        internal static DocumentChange Capture<T>(ICollection<T> added, ICollection<T> modified,
            ICollection<T> deleted, IEnumerable<string> transactions, Func<T, long> value)
        {
            int remaining = MaxIds;
            var change = new DocumentChange();
            long[] Copy(ICollection<T> ids)
            {
                int keep = Math.Min(remaining, ids.Count);
                if (keep < ids.Count) change.Truncated = true;
                remaining -= keep;
                return ids.Take(keep).Select(value).ToArray();
            }
            change.Added = Copy(added);
            change.Modified = Copy(modified);
            change.Deleted = Copy(deleted);
            change.Transactions = transactions.ToArray();
            return change;
        }

        internal static DocumentChange Unreadable() => new() { Truncated = true };
    }
}
