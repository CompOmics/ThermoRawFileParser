using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using log4net;
using ThermoFisher.CommonCore.Data;
using ThermoFisher.CommonCore.Data.FilterEnums;
using ThermoFisher.CommonCore.Data.Interfaces;

namespace ThermoRawFileParser.Writer
{
    /// <summary>
    /// Builds <see cref="ScanDependencyGraph"/>. The resolution logic is the one used by
    /// <see cref="MzMlSpectrumWriter"/> (ConstructMSSpectrum / ConstructPrecursorList), minus the mzML objects.
    /// Scans must be processed strictly in order, as the result depends on previously seen scans.
    /// </summary>
    public static class ScanDependencyGraphBuilder
    {
        private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private static readonly Regex FilterStringIsolationMzPattern = new Regex(@"ms\d+ (.+?) \[");
        private static readonly Regex FilterStringParentMzPattern = new Regex(@"pr (.+?) \[");

        // Counterpart of PrecursorInfo (level tag + reaction count) used while resolving
        private struct TreeEntry
        {
            public int Level;
            public int ReactionCount;
        }

        /// <param name="rawFile">raw file with the MS instrument selected</param>
        /// <param name="maxLevel">scans with higher MS order are ignored (same as the writers' pre-filter)</param>
        /// <param name="parseInput">used only to count warnings, may be null</param>
        public static ScanDependencyGraph Build(IRawDataPlus rawFile, int firstScanNumber, int lastScanNumber,
            int maxLevel, ParseInput parseInput = null)
        {
            // filter prefix -> latest scan with this prefix
            var precursorScanNumbers = new Dictionary<string, int> { [""] = -1 };
            var tree = new Dictionary<int, TreeEntry> { [-1] = new TreeEntry() };
            var nodes = new Dictionary<int, ScanNode>();

            for (var scanNumber = firstScanNumber; scanNumber <= lastScanNumber; scanNumber++)
            {
                try
                {
                    if ((int)rawFile.GetScanEventForScanNumber(scanNumber).MSOrder > maxLevel) continue;

                    var node = ProcessScan(rawFile, scanNumber, precursorScanNumbers, tree, parseInput);
                    nodes[scanNumber] = node;
                }
                catch (Exception ex)
                {
                    // the scan will fail in the writer as well; it does not enter the graph
                    Log.Debug($"Scan #{scanNumber} is excluded from the dependency graph: {ex.Message}");
                }
            }

            return new ScanDependencyGraph(nodes);
        }

        private static ScanNode ProcessScan(IRawDataPlus rawFile, int scanNumber,
            Dictionary<string, int> precursorScanNumbers, Dictionary<int, TreeEntry> tree, ParseInput parseInput)
        {
            var scanFilter = rawFile.GetFilterForScanNumber(scanNumber);
            var msLevel = (int)scanFilter.MSOrder;
            var scanEvent = rawFile.GetScanEventForScanNumber(scanNumber);

            ScanTrailer trailerData;
            try
            {
                trailerData = new ScanTrailer(rawFile.GetTrailerExtraInformation(scanNumber));
            }
            catch (Exception ex)
            {
                // reported (and counted) by the writer when it reads the same trailer
                Log.Debug($"Cannot load trailer information for scan {scanNumber}: {ex.Message}");
                trailerData = new ScanTrailer();
            }

            if (msLevel == 1)
            {
                precursorScanNumbers[""] = scanNumber;
                tree[scanNumber] = new TreeEntry();
                return new ScanNode(scanNumber, msLevel, 0, 0, 0, false);
            }

            Match result = null;
            if (msLevel > 1)
            {
                result = FilterStringIsolationMzPattern.Match(scanEvent.ToString());
            }
            else if (msLevel == (int)MSOrderType.Par)
            {
                result = FilterStringParentMzPattern.Match(scanEvent.ToString());
            }
            else if (msLevel != (int)MSOrderType.Nl && msLevel != (int)MSOrderType.Ng)
            {
                throw new ArgumentOutOfRangeException($"Unknown msLevel: {msLevel}");
            }

            if (result != null && result.Success)
            {
                precursorScanNumbers[result.Groups[1].Value] = scanNumber;
            }

            //update precursor scan if it is provided in trailer data
            int precursorScanNumber;
            var trailerMasterScan = trailerData.AsPositiveInt("Master Scan Number:");
            if (trailerMasterScan.HasValue)
            {
                precursorScanNumber = trailerMasterScan.Value;
            }
            else //try getting it from the scan filter
            {
                precursorScanNumber = GetParentFromScanString(precursorScanNumbers,
                    result == null ? "" : result.Groups[1].Value);
            }

            //finding precursor scan failed
            if (precursorScanNumber == -2 || !tree.ContainsKey(precursorScanNumber))
            {
                Log.Warn($"Cannot find precursor scan for scan# {scanNumber}");
                tree[precursorScanNumber] = new TreeEntry
                    { Level = msLevel, ReactionCount = FindLastReaction(scanEvent, msLevel) };
                parseInput?.NewWarn();
            }

            if (msLevel == (int)MSOrderType.Ng || msLevel == (int)MSOrderType.Nl)
            {
                // Neutral loss/gain spectra do not have precursor information
                return new ScanNode(scanNumber, msLevel, precursorScanNumber, 0, 0, false);
            }

            try
            {
                try //since there is no direct way to get the number of reactions available, it is necessary to try and fail
                {
                    scanEvent.GetReaction(tree[precursorScanNumber].ReactionCount);
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    Log.Debug($"Using Tribrid decision tree fix for scan# {scanNumber}");
                    //Is it a decision tree scheduled scan on tribrid?
                    if (msLevel == tree[precursorScanNumber].Level)
                    {
                        precursorScanNumber = GetParentFromScanString(precursorScanNumbers, result.Groups[1].Value);
                    }
                    else
                    {
                        throw new RawFileParserException(
                            $"Tribrid decision tree fix failed - cannot get reaction# {tree[precursorScanNumber].ReactionCount} from {scanEvent.ToString()}",
                            ex);
                    }
                }

                var firstReaction = tree[precursorScanNumber].ReactionCount;
                var reactionCount = CountReactions(scanEvent, firstReaction);

                tree[scanNumber] = new TreeEntry { Level = msLevel, ReactionCount = reactionCount };
                return new ScanNode(scanNumber, msLevel, precursorScanNumber, firstReaction, reactionCount, false);
            }
            catch (Exception e)
            {
                var extra = (e.InnerException is null) ? "" : $"\n{e.InnerException.StackTrace}";

                Log.Warn(
                    $"Failed creating precursor list for scan# {scanNumber} - precursor information for this and dependent scans will be empty\nException details:{e.Message}\n{e.StackTrace}\n{extra}");
                parseInput?.NewWarn();

                tree[scanNumber] = new TreeEntry { Level = 1, ReactionCount = 0 };
                return new ScanNode(scanNumber, msLevel, precursorScanNumber, 0, 0, true);
            }
        }

        /// <summary>
        /// Reaction accounting of the precursor list construction: the main reaction plus
        /// an optional supplemental activation, each taking one index
        /// </summary>
        private static int CountReactions(IScanEventBase scanEvent, int firstReaction)
        {
            var reactionCount = firstReaction;

            scanEvent.GetReaction(reactionCount);
            reactionCount++;

            //Sometimes the property of supplemental activation is not set (Tune v4 on Tribrid),
            //or is On if *at least* one of the levels had SA (i.e. not necissirily the last one), thus we need to try (and posibly fail)
            try
            {
                if (scanEvent.GetReaction(reactionCount) != null)
                {
                    reactionCount++;
                }
            }
            catch (IndexOutOfRangeException)
            {
                // If we failed do nothing
            }

            return reactionCount;
        }

        internal static int GetParentFromScanString(IReadOnlyDictionary<string, int> precursorScanNumbers,
            string scanString)
        {
            var parts = Regex.Split(scanString, " ");

            //find the position of the first (from the end) precursor with a different mass 
            //to account for possible supplementary activations written in the filter
            var lastIonMass = parts.Last().Split('@').First();
            int last = parts.Length;
            while (last > 0 &&
                   parts[last - 1].Split('@').First() == lastIonMass)
            {
                last--;
            }

            string parentFilter = String.Join(" ", parts.Take(last));
            if (precursorScanNumbers.TryGetValue(parentFilter, out var parentScan))
            {
                return parentScan;
            }

            return -2; //unsuccessful parsing
        }

        internal static int FindLastReaction(IScanEvent scanEvent, int msLevel)
        {
            int lastReactionIndex = msLevel - 2;

            //iteratively trying find the last available index for reaction
            while (true)
            {
                try
                {
                    scanEvent.GetReaction(lastReactionIndex + 1);
                }
                catch (IndexOutOfRangeException)
                {
                    //stop trying
                    break;
                }

                lastReactionIndex++;
            }

            //supplemental activation flag is on -> one of the levels (not necissirily the last one) used supplemental activation
            //check last two activations
            if (scanEvent.SupplementalActivation == TriState.On)
            {
                var lastActivation = scanEvent.GetReaction(lastReactionIndex).ActivationType;
                var beforeLastActivation = scanEvent.GetReaction(lastReactionIndex - 1).ActivationType;

                if ((beforeLastActivation == ActivationType.ElectronTransferDissociation ||
                     beforeLastActivation == ActivationType.ElectronCaptureDissociation) &&
                    (lastActivation == ActivationType.CollisionInducedDissociation ||
                     lastActivation == ActivationType.HigherEnergyCollisionalDissociation))
                    return lastReactionIndex - 1; //ETD or ECD followed by HCD or CID -> supplemental activation in the last level (move the last reaction one step back)
                else
                    return lastReactionIndex;
            }
            else //just use the last one
            {
                return lastReactionIndex;
            }
        }
    }
}
