using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;

namespace revit_mcp_plugin.Core.Documents
{
    // One per watcher. Only the Revit event thread issues sequences.
    internal sealed class DocumentSequences
    {
        private long _highest = -1;

        internal long StartLog() => checked(++_highest);

        internal long Advance(long current)
        {
            long next = checked(current + 1);
            _highest = Math.Max(_highest, next);
            return next;
        }
    }

    // Revit writes from its event thread. Socket readers take a consistent snapshot of
    // the header and immutable entries, then serialize outside the lock.
    internal sealed class DocumentChangeLog(string watchId, string documentId, bool hasSelectionEvent, DocumentSequences sequences)
    {
        private const int Capacity = 500;
        private readonly Queue<DocumentChange> _events = new(Capacity);
        private long _sequence = sequences.StartLog();
        private long? _selection = hasSelectionEvent ? 0L : null;
        private string _title, _path;
        private Lazy<string> _pathHash;
        private long _view;
        private bool _modifiable;

        internal void SetHeader(string title, string path, long? view, bool modifiable, bool savedAs = false)
        {
            lock (_events)
            {
                if (path != _path)
                {
                    _path = path;
                    _pathHash = string.IsNullOrEmpty(path) ? null : new Lazy<string>(() => HashPath(path));
                }
                _title = title;
                if (view.HasValue) _view = view.Value;
                _modifiable = modifiable;
                if (savedAs) AppendEntry(DocumentChange.Unreadable());
            }
        }

        internal void SelectionChanged()
        {
            lock (_events)
                _selection++;
        }

        internal void Append(DocumentChange change, bool? modifiable = null)
        {
            lock (_events)
            {
                AppendEntry(change);
                if (modifiable.HasValue) _modifiable = modifiable.Value;
            }
        }

        private void AppendEntry(DocumentChange change)
        {
            _sequence = sequences.Advance(_sequence);
            change.Sequence = _sequence;
            if (_events.Count == Capacity) _events.Dequeue();
            _events.Enqueue(change);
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
        private const int MaxNames = 50;
        private const int MaxNameLength = 240;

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
            var names = new List<string>();
            foreach (string name in transactions)
            {
                if (names.Count == MaxNames) { change.Truncated = true; break; }
                if (name != null && name.Length > MaxNameLength)
                {
                    change.Truncated = true;
                    int length = char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength;
                    names.Add(name.Substring(0, length));
                }
                else names.Add(name);
            }
            change.Transactions = names.ToArray();
            return change;
        }

        internal static DocumentChange Unreadable() => new() { Truncated = true };
    }
}
