using System.Collections.Generic;
using System.Linq;

namespace ThermoRawFileParser.Writer
{
    /// <summary>
    /// Format-neutral precursor information for a single scan
    /// </summary>
    public sealed class ScanNode
    {
        public int ScanNumber { get; }

        /// <summary>MS order of the scan as reported by the scan filter</summary>
        public int MSLevel { get; }

        /// <summary>
        /// Parent (master) scan number. 0 - no parent (e.g. MS1), -1 - no MS1 seen yet,
        /// -2 or a number absent from the graph - parent could not be resolved.
        /// </summary>
        public int ParentScan { get; }

        /// <summary>Index of the first reaction of this scan (the parent's reaction count)</summary>
        public int FirstReactionIndex { get; }

        /// <summary>Number of reactions consumed by this scan and all its ancestors</summary>
        public int ReactionCount { get; }

        /// <summary>
        /// True if precursor resolution failed and the scan must be written without precursor information
        /// (the same condition under which mzML writer emits an empty precursor list)
        /// </summary>
        public bool IsFallback { get; }

        public ScanNode(int scanNumber, int msLevel, int parentScan, int firstReactionIndex, int reactionCount,
            bool isFallback)
        {
            ScanNumber = scanNumber;
            MSLevel = msLevel;
            ParentScan = parentScan;
            FirstReactionIndex = firstReactionIndex;
            ReactionCount = reactionCount;
            IsFallback = isFallback;
        }
    }

    /// <summary>
    /// Read-only scan dependency graph: maps every scan to its master scan (if any).
    /// Built once by <see cref="ScanDependencyGraphBuilder"/>, safe to share between threads.
    /// </summary>
    public sealed class ScanDependencyGraph
    {
        private readonly Dictionary<int, ScanNode> _nodes;

        internal ScanDependencyGraph(Dictionary<int, ScanNode> nodes)
        {
            _nodes = nodes;
        }

        public int Count => _nodes.Count;

        public IEnumerable<ScanNode> Nodes => _nodes.Values.OrderBy(n => n.ScanNumber);

        public bool TryGetNode(int scanNumber, out ScanNode node) => _nodes.TryGetValue(scanNumber, out node);

        /// <summary>
        /// Master scan number, or 0 if the scan is unknown to the graph or has no parent
        /// </summary>
        public int GetParentScan(int scanNumber) =>
            _nodes.TryGetValue(scanNumber, out var node) ? node.ParentScan : 0;

        /// <summary>
        /// Ancestors of the scan, nearest first (parent, grandparent, ...). Stops at the first scan
        /// that is not a known node (MS1, unresolved parent).
        /// </summary>
        public IReadOnlyList<ScanNode> GetAncestors(int scanNumber)
        {
            var result = new List<ScanNode>();
            var visited = new HashSet<int> { scanNumber };

            if (!_nodes.TryGetValue(scanNumber, out var current)) return result;

            while (_nodes.TryGetValue(current.ParentScan, out var parent) && visited.Add(parent.ScanNumber))
            {
                result.Add(parent);
                current = parent;
            }

            return result;
        }
    }
}
