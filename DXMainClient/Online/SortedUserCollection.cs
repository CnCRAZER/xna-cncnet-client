using System;
using System.Collections.Generic;
using System.Linq;

namespace DTAClient.Online
{
    /// <summary>
    /// A custom collection that aims to provide quick insertion,
    /// removal and lookup operations while always keeping the list sorted
    /// by combining Dictionary and LinkedList.
    /// </summary>
    public class SortedUserCollection<T> : IUserCollection<T>
    {
        public SortedUserCollection(Func<T, T, int> userComparer)
        {
            dictionary = new Dictionary<string, LinkedListNode<T>>();
            linkedList = new LinkedList<T>();
            this.userComparer = userComparer;
        }

        private readonly Dictionary<string, LinkedListNode<T>> dictionary;
        private readonly LinkedList<T> linkedList;

        private readonly Func<T, T, int> userComparer;

        public int Count => dictionary.Count;

        public void Add(string username, T item)
        {
            if (linkedList.Count == 0)
            {
                var node = linkedList.AddFirst(item);
                dictionary.Add(username.ToLower(), node);
                return;
            }

            var currentNode = linkedList.First;
            while (true)
            {
                if (userComparer(currentNode.Value, item) > 0)
                {
                    var node = linkedList.AddBefore(currentNode, item);
                    dictionary.Add(username.ToLower(), node);
                    break;
                }

                if (currentNode.Next == null)
                {
                    var node = linkedList.AddAfter(currentNode, item);
                    dictionary.Add(username.ToLower(), node);
                    break;
                }

                currentNode = currentNode.Next;
            }
        }

        /// <summary>
        /// Adds several users at once. The result is the same as calling
        /// <see cref="Add"/> for each of them in order, but the list is walked
        /// only once instead of once per user.
        /// </summary>
        /// <remarks>
        /// A user list (NAMES) reply carries up to about 50 names, and joining a
        /// channel of 1000 users used to cost about half a million name comparisons
        /// on the UI thread, because each name was inserted by walking the list from
        /// its start. The names must not already be in the collection or repeat in
        /// <paramref name="items"/>.
        /// </remarks>
        public void AddRange(IReadOnlyList<(string Username, T Item)> items)
        {
            if (items.Count == 0)
                return;

            // OrderBy is a stable sort, so users that compare as equal keep their
            // order, the same as adding them one by one.
            var sortedItems = items.OrderBy(i => i.Item, Comparer<T>.Create((a, b) => userComparer(a, b)));

            var currentNode = linkedList.First;

            foreach (var (username, item) in sortedItems)
            {
                // Add() places a user before the first node that compares greater,
                // so skip every node that doesn't.
                while (currentNode != null && userComparer(currentNode.Value, item) <= 0)
                    currentNode = currentNode.Next;

                var node = currentNode == null
                    ? linkedList.AddLast(item)
                    : linkedList.AddBefore(currentNode, item);

                dictionary.Add(username.ToLower(), node);
            }
        }

        public bool Remove(string username)
        {
            if (dictionary.TryGetValue(username.ToLower(), out var node))
            {
                linkedList.Remove(node);
                dictionary.Remove(username.ToLower());
                return true;
            }

            return false;
        }

        public T Find(string username)
        {
            if (dictionary.TryGetValue(username.ToLower(), out var node))
                return node.Value;

            return default(T);
        }

        public void Reinsert(string username)
        {
            var existing = Find(username.ToLower());
            if (existing == null)
                return;

            Remove(username);
            Add(username, existing);
        }

        public void Clear()
        {
            linkedList.Clear();
            dictionary.Clear();
        }

        public LinkedListNode<T> GetFirst() => linkedList.First;

        public void DoForAllUsers(Action<T> action)
        {
            var current = linkedList.First;
            while (current != null)
            {
                action(current.Value);
                current = current.Next;
            }
        }
    }
}
