using System.Buffers;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;

namespace RTSharp.Shared.Utils
{
    public static class ObservableCollectionExtensions
    {
        public static void Sort<T>(this ObservableCollection<T> Collection, IComparer<T> Comparer)
        {
            var count = Collection.Count;

            // Already sorted fast path
            var ordered = 1;
            while (ordered < count && Comparer.Compare(Collection[ordered - 1], Collection[ordered]) <= 0)
                ordered++;
            if (ordered >= count)
                return;

            var items = ArrayPool<T>.Shared.Rent(count);
            var rented = ArrayPool<int>.Shared.Rent(count * 2);
            try {
                Collection.CopyTo(items, 0);
                Span<int> buffer = rented;

                // order[rank] is the current index of the item ranked there
                var order = buffer[..count];
                for (var x = 0;x < count;x++)
                    order[x] = x;
                items.AsSpan(0, count).SortStable(order, Comparer);

                var ranks = buffer.Slice(count, count);
                for (var x = 0;x < count;x++)
                    ranks[order[x]] = x;

                Collection.MoveToRanks(ranks);
            } finally {
                ArrayPool<int>.Shared.Return(rented);
                ArrayPool<T>.Shared.Return(items, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            }
        }

        /// <summary>
        /// Inserts <paramref name="Items"/> into the already sorted collection at their sorted positions, each after the items comparing equal to it
        /// </summary>
        public static void InsertSorted<T>(this ObservableCollection<T> Collection, Span<T> Items, IComparer<T> Comparer)
        {
            Items.Sort(Comparer);

            // Items go in ascending order, so each search starts right after the previous insert
            var lo = 0;
            foreach (var item in Items) {
                var hi = Collection.Count;
                while (lo < hi) {
                    var mid = (lo + hi) / 2;
                    if (Comparer.Compare(Collection[mid], item) <= 0)
                        lo = mid + 1;
                    else
                        hi = mid;
                }

                Collection.Insert(lo++, item);
            }
        }

        /// <summary>
        /// Sorts <paramref name="Items"/> along with <paramref name="Indices"/>; items comparing equal end up in ascending index order
        /// </summary>
        public static void SortStable<T>(this Span<T> Items, Span<int> Indices, IComparer<T> Comparer)
        {
            Items.Sort(Indices, Comparer);

            for (int start = 0, x = 1;x <= Items.Length;x++) {
                if (x < Items.Length && Comparer.Compare(Items[x - 1], Items[x]) == 0)
                    continue;

                Indices[start..x].Sort(Items[start..x]);
                start = x;
            }
        }

        /// <summary>
        /// Moves every item to the index its rank gives with the fewest moves: items whose ranks already increase relative to each other stay, every other item moves once
        /// </summary>
        /// <param name="Ranks">Rank of the item at each index, a permutation of 0 to Count - 1; kept in step with the collection while moving</param>
        public static void MoveToRanks<T>(this ObservableCollection<T> Collection, Span<int> Ranks)
        {
            var count = Ranks.Length;
            var rented = ArrayPool<int>.Shared.Rent(count * 2);
            try {
                Span<int> buffer = rented;

                // Longest run of ranks already increasing in the current order; tails[k] is the lowest rank ending a run of length k + 1
                var tails = buffer[..count];
                var prev = buffer.Slice(count, count);
                var length = 0;
                foreach (var rank in Ranks) {
                    // Ranks are unique, so the search always misses and gives the insertion point
                    var at = ~tails[..length].BinarySearch(rank);
                    prev[rank] = at > 0 ? tails[at - 1] : -1;
                    tails[at] = rank;
                    if (at == length)
                        length++;
                }

                if (length == count)
                    return;

                // Walk the run back into tails, leaving the ranks that stay in ascending order
                for (int k = length - 1, rank = tails[k];k >= 0;rank = prev[rank])
                    tails[k--] = rank;

                // Items ranked below x are in sorted order ahead of every staying item ranked above, so each moving item goes right after the item ranked before it
                var stays = 0;
                var last = -1;
                for (var x = 0;x < count;x++) {
                    if (stays < length && tails[stays] == x) {
                        stays++;
                        last += 1 + Ranks[(last + 1)..].IndexOf(x);
                        continue;
                    }

                    var from = Ranks.IndexOf(x);
                    var to = from < last ? last : last + 1;
                    last = to;
                    if (from == to)
                        continue;

                    if (from < to)
                        Ranks[(from + 1)..(to + 1)].CopyTo(Ranks[from..]);
                    else
                        Ranks[to..from].CopyTo(Ranks[(to + 1)..]);
                    Ranks[to] = x;
                    Collection.Move(from, to);
                }
            } finally {
                ArrayPool<int>.Shared.Return(rented);
            }
        }
    }
}
