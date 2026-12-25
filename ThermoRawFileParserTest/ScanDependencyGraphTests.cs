using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Serialization;
using NUnit.Framework;
using ThermoFisher.CommonCore.Data;
using ThermoFisher.CommonCore.Data.Business;
using ThermoRawFileParser;
using ThermoRawFileParser.Writer;
using ThermoRawFileParser.Writer.MzML;

namespace ThermoRawFileParserTest
{
    [TestFixture]
    public class ScanDependencyGraphTests
    {
        private static readonly string TestRawFile =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"Data/small.RAW");

        private static ScanDependencyGraph BuildGraph(string path)
        {
            using (var rawFile = RawFileReaderFactory.ReadFile(path))
            {
                rawFile.SelectInstrument(Device.MS, 1);
                return ScanDependencyGraphBuilder.Build(rawFile, rawFile.RunHeaderEx.FirstSpectrum,
                    rawFile.RunHeaderEx.LastSpectrum, new ParseInput().MaxLevel);
            }
        }

        [Test]
        public void TestGraphCoversAllScans()
        {
            var graph = BuildGraph(TestRawFile);

            Assert.That(graph.Count, Is.EqualTo(48));
            foreach (var node in graph.Nodes.Where(n => n.MSLevel == 1))
            {
                Assert.That(node.ParentScan, Is.EqualTo(0));
            }

            foreach (var node in graph.Nodes.Where(n => n.MSLevel > 1))
            {
                Assert.That(node.IsFallback, Is.False);
                Assert.That(graph.TryGetNode(node.ParentScan, out var parent), Is.True);
                Assert.That(parent.ScanNumber, Is.LessThan(node.ScanNumber));
                Assert.That(node.FirstReactionIndex, Is.EqualTo(parent.ReactionCount));
                Assert.That(node.ReactionCount, Is.GreaterThan(node.FirstReactionIndex));
            }
        }

        [Test]
        public void TestGraphMatchesMzmlPrecursorReferences()
        {
            var graph = BuildGraph(TestRawFile);

            var tempFilePath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(tempFilePath);
            try
            {
                var parseInput = new ParseInput(TestRawFile, null, tempFilePath, OutputFormat.MzML);
                RawFileParser.Parse(parseInput);

                using (var fs = new FileStream(Path.Combine(tempFilePath, "small.mzML"), FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite))
                {
                    var mzml = (mzMLType)new XmlSerializer(typeof(mzMLType)).Deserialize(fs);
                    var scanPattern = new Regex(@"scan=(\d+)");

                    foreach (var spectrum in mzml.run.spectrumList.spectrum)
                    {
                        var scan = int.Parse(scanPattern.Match(spectrum.id).Groups[1].Value);
                        var precursors = spectrum.precursorList?.precursor;

                        if (precursors == null || precursors.Length == 0)
                        {
                            Assert.That(graph.GetParentScan(scan), Is.EqualTo(0), $"scan {scan}");
                            continue;
                        }

                        var reference = int.Parse(scanPattern.Match(precursors[0].spectrumRef).Groups[1].Value);
                        Assert.That(graph.GetParentScan(scan), Is.EqualTo(reference), $"scan {scan}");
                        Assert.That(graph.GetAncestors(scan).Count, Is.EqualTo(
                            precursors.Select(p => p.spectrumRef).Distinct().Count()), $"scan {scan}");
                    }
                }
            }
            finally
            {
                Directory.Delete(tempFilePath, true);
            }
        }
    }
}
