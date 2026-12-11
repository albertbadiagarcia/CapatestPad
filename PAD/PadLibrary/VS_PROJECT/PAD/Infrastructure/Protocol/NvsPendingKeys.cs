using System;
using System.Collections.Generic;

namespace Capatest.Pad
{
    /// <summary>
    /// Keys sent with "nvs get" still waiting for an answer, in send order.
    /// A lost answer is skipped instead of shifting every later "key not found" onto the wrong key.
    /// </summary>
    internal sealed class NvsPendingKeys
    {
        internal static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromSeconds(2);

        private readonly LinkedList<KeyValuePair<string, DateTime>> _keys = new LinkedList<KeyValuePair<string, DateTime>>();
        private readonly TimeSpan _staleAfter;
        private readonly Func<DateTime> _utcNow;

        public NvsPendingKeys()
            : this(DefaultStaleAfter, () => DateTime.UtcNow)
        {
        }

        public NvsPendingKeys(TimeSpan staleAfter, Func<DateTime> utcNow)
        {
            _staleAfter = staleAfter;
            _utcNow = utcNow;
        }

        public int Count
        {
            get
            {
                lock (_keys)
                {
                    return _keys.Count;
                }
            }
        }

        public void Add(string key)
        {
            lock (_keys)
            {
                _keys.AddLast(new KeyValuePair<string, DateTime>(key, _utcNow()));
            }
        }

        public void Answered(string key)
        {
            lock (_keys)
            {
                LinkedListNode<KeyValuePair<string, DateTime>> node = _keys.First;
                while (node != null && !string.Equals(node.Value.Key, key, StringComparison.Ordinal))
                {
                    node = node.Next;
                }
                if (node == null)
                {
                    return;
                }
                while (_keys.First != node)
                {
                    _keys.RemoveFirst();
                }
                _keys.RemoveFirst();
            }
        }

        public string TakeNotFound()
        {
            lock (_keys)
            {
                DateTime now = _utcNow();
                while (_keys.Count > 1 && now - _keys.First.Value.Value > _staleAfter)
                {
                    _keys.RemoveFirst();
                }
                if (_keys.Count == 0)
                {
                    return null;
                }
                string key = _keys.First.Value.Key;
                _keys.RemoveFirst();
                return key;
            }
        }
    }
}
