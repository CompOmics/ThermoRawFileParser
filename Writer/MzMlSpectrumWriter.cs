using ComponentAce.Compression.Libs.zlib;
using log4net;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Serialization;
using ThermoFisher.CommonCore.Data;
using ThermoFisher.CommonCore.Data.Business;
using ThermoFisher.CommonCore.Data.FilterEnums;
using ThermoFisher.CommonCore.Data.Interfaces;
using ThermoRawFileParser.Util;
using ThermoRawFileParser.Writer.MzML;

namespace ThermoRawFileParser.Writer
{
    public class MzMlSpectrumWriter : SpectrumWriter
    {
        private static readonly ILog Log =
            LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        // Tune version < 3 produces multiple trailer entry like "SPS Mass [number]"
        private readonly Regex _spSentry = new Regex(@"SPS Mass\s+\d+:");

        // Tune version == 3 produces trailer entry "SPS Masses/Continued"
        private readonly Regex _spSentry3 = new Regex(@"SPS Masses(?:\s+Continued)?:");

        private IRawDataPlus _rawFile;

        // Dictionary to keep track of the different mass analyzers (key: Thermo MassAnalyzerType; value: the reference string)       
        // Precursor lists built for already written scans; a child scan appends the lists of its parent
        private readonly Dictionary<int, PrecursorType[]> _precursorLists = new Dictionary<int, PrecursorType[]>();

        private readonly Dictionary<MassAnalyzerType, string> _massAnalyzers =
            new Dictionary<MassAnalyzerType, string>();

        // Dictionary to keep track of the different ionization modes (key: Thermo IonizationModeType; value: the reference string)
        private readonly Dictionary<IonizationModeType, CVParamType> _ionizationTypes =
            new Dictionary<IonizationModeType, CVParamType>();

        private const string SourceFileId = "RAW1";
        private readonly XmlSerializerFactory _factory = new XmlSerializerFactory();
        private const string Ns = "http://psi.hupo.org/ms/mzml";
        private readonly XmlSerializer _cvParamSerializer;
        private readonly XmlSerializerNamespaces _mzMlNamespace;
        private readonly bool _doIndexing;
        private readonly int _osOffset;

        private XmlWriter _writer;

        public MzMlSpectrumWriter(ParseInput parseInput) : base(parseInput)
        {
            _cvParamSerializer = _factory.CreateSerializer(typeof(CVParamType));
            _mzMlNamespace = new XmlSerializerNamespaces();
            _mzMlNamespace.Add(string.Empty, "http://psi.hupo.org/ms/mzml");
            _doIndexing = ParseInput.OutputFormat == OutputFormat.IndexMzML;
            _osOffset = Environment.NewLine == "\n" ? 0 : 1;
        }

        /// <inheritdoc />
        public override void Write(IRawDataPlus rawFile, int firstScanNumber, int lastScanNumber)
        {
            _rawFile = rawFile;

            var spectrumOffSets = new OrderedDictionary();
            var chromatogramOffSets = new OrderedDictionary();

            ConfigureWriter(".mzML");

            XmlSerializer serializer;
            var settings = new XmlWriterSettings {Indent = true, Encoding = new UTF8Encoding()};
            var sha1 = SHA1.Create();
            CryptoStream cryptoStream = null;
            if (_doIndexing)
            {
                cryptoStream = new CryptoStream(Writer.BaseStream, sha1, CryptoStreamMode.Write);
                _writer = XmlWriter.Create(cryptoStream, settings);
            }
            else
            {
                _writer = XmlWriter.Create(Writer, settings);
            }

            try
            {
                _writer.WriteStartDocument();

                if (_doIndexing)
                {
                    // IndexedmzML
                    WriteStartElementWithNamespace("indexedmzML");
                    WriteAttributeString("xmlns", "xsi", "http://www.w3.org/2001/XMLSchema-instance");
                    WriteAttributeString("xsi", "schemaLocation",
                        "http://psi.hupo.org/ms/mzml http://psidev.info/files/ms/mzML/xsd/mzML1.1.2_idx.xsd");
                }

                // MzML
                WriteStartElementWithNamespace("mzML");
                WriteAttributeString("xmlns", "xsi", "http://www.w3.org/2001/XMLSchema-instance");
                WriteAttributeString("xsi", "schemaLocation",
                    "http://psi.hupo.org/ms/mzml http://psidev.info/files/ms/mzML/xsd/mzML1.1.0.xsd");
                _writer.WriteAttributeString("version", "1.1.0");
                _writer.WriteAttributeString("id", ParseInput.RawFileNameWithoutExtension);

                // CV list
                serializer = _factory.CreateSerializer(typeof(CVType));
                _writer.WriteStartElement("cvList");
                _writer.WriteAttributeString("count", "2");
                Serialize(serializer, new CVType
                {
                    URI = @"https://raw.githubusercontent.com/HUPO-PSI/psi-ms-CV/master/psi-ms.obo",
                    fullName = "Mass spectrometry ontology",
                    id = "MS",
                    version = "4.1.204"
                });
                Serialize(serializer, new CVType
                {
                    URI =
                        @"https://raw.githubusercontent.com/bio-ontology-research-group/unit-ontology/master/unit.obo",
                    fullName = "Unit Ontology",
                    id = "UO",
                    version = "09:04:2014"
                });
                _writer.WriteEndElement(); // cvList                

                // FileDescription
                _writer.WriteStartElement("fileDescription");
                //   fileContent
                _writer.WriteStartElement("fileContent");

                //accumulating different types of file content
                HashSet<CVParamType> content = new HashSet<CVParamType>(new CVComparer());

                if (_rawFile.HasMsData)
                {
                    var scanCounts = WriterUtil.CountScanOrder(_rawFile);
                    //Sum all scans with MSOrder > 1
                    int nMSn = scanCounts.Sum(o => (int)o.Key > 1 ? o.Value : 0);
                    // MS1
                    if (ParseInput.MsLevel.Contains(1) && scanCounts[MSOrderType.Ms] > 0)
                    content.Add(new CVParamType
                    {
                        accession = "MS:1000579",
                        name = "MS1 spectrum",
                        cvRef = "MS",
                        value = ""
                    });
                    // MSn
                    if(ParseInput.MsLevel.Any(n => n > 1) && nMSn > 0)
                    content.Add(new CVParamType
                    {
                        accession = "MS:1000580",
                        name = "MSn spectrum",
                        cvRef = "MS",
                        value = ""
                    });
                    if (scanCounts[MSOrderType.Par] > 0)
                        content.Add(new CVParamType
                        {
                            accession = "MS:1000341",
                            name = "precursor ion spectrum",
                            cvRef = "MS",
                            value = ""
                        });
                    if (scanCounts[MSOrderType.Nl] > 0)
                        content.Add(new CVParamType
                        {
                            accession = "MS:1000326",
                            name = "constant neutral loss spectrum",
                            cvRef = "MS",
                            value = ""
                        });
                    if (scanCounts[MSOrderType.Ng] > 0)
                        content.Add(new CVParamType
                        {
                            accession = "MS:1000325",
                            name = "constant neutral gain spectrum",
                            cvRef = "MS",
                            value = ""
                        });
                    // Ion current chromatogram
                    content.Add(OntologyMapping.GetChromatogramType("current"));
                }

                // Other detector data
                if (ParseInput.AllDetectors)
                {
                    // PDA spectrum
                    if (_rawFile.GetInstrumentCountOfType(Device.Pda) > 0)
                    {
                        content.Add(new CVParamType
                        {
                            accession = "MS:1000806",
                            name = "absorption spectrum",
                            cvRef = "MS",
                            value = ""
                        });
                    }

                    // Absorption chromatogram
                    if (_rawFile.GetInstrumentCountOfType(Device.Pda) > 0 ||
                        _rawFile.GetInstrumentCountOfType(Device.UV) > 0)
                    {
                        content.Add(OntologyMapping.GetChromatogramType("absorption")); 
                    }
                    //non-standard chromatograms pressure, flow, FID, etc
                    foreach (var deviceType in new Device[2] { Device.Analog, Device.MSAnalog })
                    {
                        for (int nrI = 1; nrI < _rawFile.GetInstrumentCountOfType(deviceType) + 1; nrI++)
                        {
                            _rawFile.SelectInstrument(deviceType, nrI);

                            var instData = _rawFile.GetInstrumentData();

                            for (int channel = 0; channel < instData.ChannelLabels.Length; channel++)
                            {
                                var channelName = instData.ChannelLabels[channel];
                                if (channelName.ToLower().Contains("pressure"))
                                    content.Add(OntologyMapping.GetChromatogramType("pressure"));
                                else if (channelName.ToLower().Contains("flow"))
                                    content.Add(OntologyMapping.GetChromatogramType("flow"));

                                else if (channelName.ToLower().Contains("fid"))
                                    content.Add(OntologyMapping.GetChromatogramType("current"));
                                else
                                    content.Add(OntologyMapping.GetChromatogramType("unknown"));
                            }
                        }
                    }
                    _rawFile.SelectMsData();
                }

                //write content
                foreach (var item in content)
                {
                    SerializeCvParam(item);
                }

                _writer.WriteEndElement(); // fileContent                

                // SourceFileList
                _writer.WriteStartElement("sourceFileList");
                _writer.WriteAttributeString("count", "1");
                // SourceFile
                _writer.WriteStartElement("sourceFile");
                _writer.WriteAttributeString("id", SourceFileId);
                _writer.WriteAttributeString("name", ParseInput.RawFileNameWithoutExtension);
                _writer.WriteAttributeString("location", "file:///" + ParseInput.RawFilePath);
                SerializeCvParam(new CVParamType
                {
                    accession = "MS:1000768",
                    name = "Thermo nativeID format",
                    cvRef = "MS",
                    value = ""
                });
                SerializeCvParam(new CVParamType
                {
                    accession = "MS:1000563",
                    name = "Thermo RAW format",
                    cvRef = "MS",
                    value = ""
                });
                SerializeCvParam(new CVParamType
                {
                    accession = "MS:1000569",
                    name = "SHA-1",
                    cvRef = "MS",
                    value = CalculateSHAChecksum()
                });
                _writer.WriteEndElement(); // sourceFile                
                _writer.WriteEndElement(); // sourceFileList               
                _writer.WriteEndElement(); // fileDescription                

                //default instrument model
                var instrumentModel = new CVParamType();

                if (_rawFile.HasMsData)
                {
                    var instrumentData = _rawFile.GetInstrumentData();

                    // ReferenceableParamGroupList   
                    _writer.WriteStartElement("referenceableParamGroupList");
                    _writer.WriteAttributeString("count", "1");
                    // ReferenceableParamGroup
                    _writer.WriteStartElement("referenceableParamGroup");
                    _writer.WriteAttributeString("id", "commonInstrumentParams");

                    instrumentModel = OntologyMapping.GetInstrumentModel(instrumentData.Model);
                    SerializeCvParam(instrumentModel);

                    //Update the definition of FTMS
                    OntologyMapping.UpdateFTMSDefinition(instrumentData.Model);

                    SerializeCvParam(new CVParamType
                    {
                        cvRef = "MS",
                        accession = "MS:1000529",
                        name = "instrument serial number",
                        value = instrumentData.SerialNumber
                    });
                    _writer.WriteEndElement(); // referenceableParamGroup                
                    _writer.WriteEndElement(); // referenceableParamGroupList
                }

                // SoftwareList      
                _writer.WriteStartElement("softwareList");
                _writer.WriteAttributeString("count", "1");
                // Software
                _writer.WriteStartElement("software");
                _writer.WriteAttributeString("id", "ThermoRawFileParser");
                _writer.WriteAttributeString("version", MainClass.Version);
                SerializeCvParam(new CVParamType
                {
                    accession = "MS:1003145",
                    name = "ThermoRawFileParser",
                    cvRef = "MS"
                });
                _writer.WriteEndElement(); // software                
                _writer.WriteEndElement(); // softwareList                                                                                

                Log.Debug("Populating instrument configurations");
                if (_rawFile.HasMsData)
                {
                    PopulateInstrumentConfigurationList(firstScanNumber, lastScanNumber, instrumentModel);
                }
                else 
                {
                    _writer.WriteStartElement("instrumentConfigurationList");
                    _writer.WriteAttributeString("count", "1");
                    _writer.WriteStartElement("instrumentConfiguration");
                    _writer.WriteAttributeString("id", "IC1");
                    _writer.WriteEndElement(); // instrumentConfiguration
                    _writer.WriteEndElement(); // instrumentConfigurationList
                }

                // DataProcessingList
                _writer.WriteStartElement("dataProcessingList");
                _writer.WriteAttributeString("count", "1");
                // DataProcessing
                _writer.WriteStartElement("dataProcessing");
                _writer.WriteAttributeString("id", "ThermoRawFileParserProcessing");
                // ProcessingMethod
                _writer.WriteStartElement("processingMethod");
                _writer.WriteAttributeString("order", "0");
                _writer.WriteAttributeString("softwareRef", "ThermoRawFileParser");
                SerializeCvParam(new CVParamType
                {
                    accession = "MS:1000544",
                    cvRef = "MS",
                    name = "Conversion to mzML",
                    value = ""
                });
                _writer.WriteEndElement(); // processingMethod  
                if (_rawFile.HasMsData && ParseInput.NoPeakPicking.Count < ParseInput.AllLevels.Count)
                {
                    _writer.WriteStartElement("processingMethod");
                    _writer.WriteAttributeString("order", "1");
                    _writer.WriteAttributeString("softwareRef", "ThermoRawFileParser");
                    SerializeCvParam(new CVParamType
                    {
                        accession = "MS:1000035",
                        cvRef = "MS",
                        name = "peak picking",
                        value = ""
                    });
                    _writer.WriteEndElement(); // processingMethod
                }

                _writer.WriteEndElement(); // dataProcessing
                _writer.WriteEndElement(); // dataProcessingList

                // Run
                _writer.WriteStartElement("run");
                _writer.WriteAttributeString("id", GetNCName(ParseInput.RawFileNameWithoutExtension));
                _writer.WriteAttributeString("defaultInstrumentConfigurationRef", "IC1");
                _writer.WriteAttributeString("startTimeStamp",
                    XmlConvert.ToString(_rawFile.CreationDate, XmlDateTimeSerializationMode.Utc));
                _writer.WriteAttributeString("defaultSourceFileRef", SourceFileId);

                //indices
                int index = 0;
                int lastScanProgress;

                // SpectrumList
                _writer.WriteStartElement("spectrumList");
                _writer.WriteAttributeString("count", GetTotalScanNumber());
                _writer.WriteAttributeString("defaultDataProcessingRef", "ThermoRawFileParserProcessing");

                if (_rawFile.HasMsData)
                {
                    serializer = _factory.CreateSerializer(typeof(SpectrumType));
                    
                    Log.Info("Building scan dependency graph");
                    BuildScanGraph(_rawFile, firstScanNumber, lastScanNumber, ParseInput.MaxLevel, ParseInput);
                    _precursorLists.Clear();

                    // MS Spectra
                    index = 0;
                    lastScanProgress = 0;

                    Log.Info(String.Format("Processing {0} MS scans", +(1 + lastScanNumber - firstScanNumber)));

                    for (var scanNumber = firstScanNumber; scanNumber <= lastScanNumber; scanNumber++)
                    {
                        if (ParseInput.LogFormat == LogFormat.DEFAULT)
                        {
                            var scanProgress = (int)((double)scanNumber / (lastScanNumber - firstScanNumber + 1) * 100);
                            if (scanProgress % ProgressPercentageStep == 0)
                            {
                                if (scanProgress != lastScanProgress)
                                {
                                    Console.Write("" + scanProgress + "% ");
                                    lastScanProgress = scanProgress;
                                }
                            }
                        }


                        SpectrumType spectrum = null;
                        int level;

                        try
                        {
                            level = (int) _rawFile.GetScanEventForScanNumber(scanNumber).MSOrder; //applying MS level pre filter
                            if (level <= ParseInput.MaxLevel)
                                spectrum = ConstructMSSpectrum(scanNumber);
                        }
                        catch (Exception ex)
                        {
                            Log.Error($"Scan #{scanNumber} cannot be processed because of the following exception: {ex.Message}");
                            Log.Debug($"{ex.StackTrace}\n{ex.InnerException}");
                            ParseInput.NewError();
                        }

                        level = spectrum != null ? (int)_rawFile.GetScanEventForScanNumber(scanNumber).MSOrder : 0;

                        if (spectrum != null && ParseInput.MsLevel.Contains(level)) //applying final MS filter
                        {
                            spectrum.index = index.ToString();
                            if (_doIndexing)
                            {
                                // flush the writers before getting the position                
                                _writer.Flush();
                                Writer.Flush();
                                if (spectrumOffSets.Count != 0)
                                {
                                    spectrumOffSets.Add(spectrum.id, Writer.BaseStream.Position + 6 + _osOffset);
                                }
                                else
                                {
                                    spectrumOffSets.Add(spectrum.id, Writer.BaseStream.Position + 7 + _osOffset);
                                }
                            }

                            Serialize(serializer, spectrum);

                            index++;
                        }
                    }
                }

                if (ParseInput.LogFormat == LogFormat.DEFAULT)
                {
                    Console.WriteLine();
                }

                // PDA spectra
                if (ParseInput.AllDetectors && _rawFile.GetInstrumentCountOfType(Device.Pda) > 0)
                {
                    for (int nrI = 1; nrI < _rawFile.GetInstrumentCountOfType(Device.Pda) + 1; nrI++)
                    {
                        _rawFile.SelectInstrument(Device.Pda, nrI);
                        firstScanNumber = _rawFile.RunHeader.FirstSpectrum;
                        lastScanNumber = _rawFile.RunHeader.LastSpectrum;
                        lastScanProgress = 0;

                        Log.Info(String.Format("Processing {0} PDA scans from Device #{1}",
                            (1 + lastScanNumber - firstScanNumber), nrI));

                        for (var scanNumber = firstScanNumber; scanNumber <= lastScanNumber; scanNumber++)
                        {
                            if (ParseInput.LogFormat == LogFormat.DEFAULT)
                            {
                                var scanProgress =
                                    (int) ((double) scanNumber / (lastScanNumber - firstScanNumber + 1) * 100);
                                if (scanProgress % ProgressPercentageStep == 0)
                                {
                                    if (scanProgress != lastScanProgress)
                                    {
                                        Console.Write("" + scanProgress + "% ");
                                        lastScanProgress = scanProgress;
                                    }
                                }
                            }

                            SpectrumType spectrum = null;

                            try
                            {
                                spectrum = ConstructPDASpectrum(scanNumber, nrI);
                            }
                            catch (Exception ex)
                            {
                                Log.Error($"Scan #{scanNumber} cannot be processed because of the following exception: {ex.Message}");
                                Log.Debug($"{ex.StackTrace}\n{ex.InnerException}");
                                ParseInput.NewError();
                            }

                            if (spectrum != null)
                            {
                                spectrum.index = index.ToString();
                                if (_doIndexing)
                                {
                                    // flush the writers before getting the position                
                                    _writer.Flush();
                                    Writer.Flush();
                                    if (spectrumOffSets.Count != 0)
                                    {
                                        spectrumOffSets.Add(spectrum.id, Writer.BaseStream.Position + 6 + _osOffset);
                                    }
                                    else
                                    {
                                        spectrumOffSets.Add(spectrum.id, Writer.BaseStream.Position + 7 + _osOffset);
                                    }
                                }

                                Serialize(serializer, spectrum);

                                Log.Debug("Spectrum added to list of spectra -- ID " + spectrum.id);

                                index++;
                            }
                        }
                    }
                }

                if (ParseInput.LogFormat == LogFormat.DEFAULT)
                {
                    Console.WriteLine();
                }

                _writer.WriteEndElement(); // spectrumList                                                

                index = 0;
                var chromatograms = ConstructChromatograms();
                if (!chromatograms.IsNullOrEmpty())
                {
                    // ChromatogramList
                    _writer.WriteStartElement("chromatogramList");
                    _writer.WriteAttributeString("count", chromatograms.Count.ToString());
                    _writer.WriteAttributeString("defaultDataProcessingRef", "ThermoRawFileParserProcessing");
                    serializer = _factory.CreateSerializer(typeof(ChromatogramType));
                    chromatograms.ForEach(chromatogram =>
                    {
                        chromatogram.index = index.ToString();
                        if (_doIndexing)
                        {
                            // Flush the writers before getting the position
                            _writer.Flush();
                            Writer.Flush();
                            if (chromatogramOffSets.Count != 0)
                            {
                                chromatogramOffSets.Add(chromatogram.id,
                                    Writer.BaseStream.Position + 6 + _osOffset);
                            }
                            else
                            {
                                chromatogramOffSets.Add(chromatogram.id,
                                    Writer.BaseStream.Position + 7 + _osOffset);
                            }
                        }

                        Serialize(serializer, chromatogram);

                        index++;
                    });

                    _writer.WriteEndElement(); // chromatogramList                    
                }

                _writer.Flush();
                _writer.WriteEndElement(); // run
                _writer.Flush();
                _writer.WriteEndElement(); // mzML                

                if (_doIndexing)
                {
                    _writer.Flush();
                    Writer.Flush();

                    var indexListPosition = Writer.BaseStream.Position + _osOffset;

                    // IndexList
                    _writer.WriteStartElement("indexList");
                    var indexCount = ((spectrumOffSets.Count > 0) ? 1 : 0) + (chromatograms.IsNullOrEmpty() ? 0 : 1);
                    _writer.WriteAttributeString("count", indexCount.ToString());
                    // Index
                    
                    if (spectrumOffSets.Count > 0)
                    {
                        _writer.WriteStartElement("index");
                        _writer.WriteAttributeString("name", "spectrum");
                        var spectrumOffsetEnumerator = spectrumOffSets.GetEnumerator();
                        while (spectrumOffsetEnumerator.MoveNext())
                        {
                            // Offset
                            _writer.WriteStartElement("offset");
                            _writer.WriteAttributeString("idRef", spectrumOffsetEnumerator.Key.ToString());
                            _writer.WriteString(spectrumOffsetEnumerator.Value.ToString());
                            _writer.WriteEndElement(); // offset                    
                        }

                        _writer.WriteEndElement(); // index                
                    }

                    if (!chromatograms.IsNullOrEmpty())
                    {
                        // Index
                        _writer.WriteStartElement("index");
                        _writer.WriteAttributeString("name", "chromatogram");
                        var chromatogramOffsetEnumerator = chromatogramOffSets.GetEnumerator();
                        while (chromatogramOffsetEnumerator.MoveNext())
                        {
                            // Offset
                            _writer.WriteStartElement("offset");
                            _writer.WriteAttributeString("idRef", chromatogramOffsetEnumerator.Key.ToString());
                            _writer.WriteString(chromatogramOffsetEnumerator.Value.ToString());
                            _writer.WriteEndElement(); // offset                        
                        }

                        _writer.WriteEndElement(); // index                    
                    }

                    _writer.WriteEndElement(); // indexList                                                

                    // IndexListOffset
                    _writer.WriteStartElement("indexListOffset");
                    _writer.WriteString(indexListPosition.ToString());
                    _writer.WriteEndElement(); // indexListOffset                                                

                    // FileChecksum
                    _writer.WriteStartElement("fileChecksum");
                    _writer.WriteString("");

                    _writer.Flush();
                    Writer.Flush();

                    // Write data here
                    cryptoStream.FlushFinalBlock();
                    var hash = sha1.Hash;

                    // Do this for avoiding the "Hash must be finalized before the hash value is retrieved"
                    // error on Windows 
                    sha1.Initialize();

                    _writer.WriteValue(BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant());
                    _writer.WriteEndElement(); // fileChecksum
                    _writer.WriteEndElement(); // indexedmzML                                           
                }

                _writer.WriteEndDocument();
            }
            finally
            {
                _writer.Flush();
                _writer.Close();

                Writer.Flush();
                Writer.Close();
            }

            // In case of indexed mzML, change the extension from xml to mzML and check for the gzip option
            if (_doIndexing && ParseInput.Gzip)
            {
                var mzMLFile = new FileInfo(ParseInput.OutputDirectory + "//" +
                                            ParseInput.RawFileNameWithoutExtension + ".mzML");
                var gzipMzMLFile = new FileInfo(string.Concat(mzMLFile.FullName, ".gz"));
                using (var fileToBeZippedAsStream = mzMLFile.OpenRead())
                using (var gzipTargetAsStream = gzipMzMLFile.Create())
                using (var gzipStream = new GZipStream(gzipTargetAsStream, CompressionMode.Compress))
                {
                    try
                    {
                        fileToBeZippedAsStream.CopyTo(gzipStream);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex);
                        ParseInput.NewError();
                    }
                }

                // Remove the unzipped mzML file
                mzMLFile.Delete();
            }
        }

        private string GetNCName(string filename)
        {
            string result = Regex.Replace(filename, @"[^\d\w\.\-]+", "_");

            if (Regex.IsMatch(result, @"^\d"))
            {
                result = $"_{result}";
            }

            return result;
        }

        private string GetTotalScanNumber()
        {
            // Save the last selected instrument
            var lastSelectedInstrument = _rawFile.SelectedInstrument;
            var numScans = 0;

            if (_rawFile.HasMsData)
            {
                _rawFile.SelectInstrument(Device.MS, 1);

                var levelFilter = _rawFile.GetFilterFromString("");

                foreach (var level in ParseInput.MsLevel)
                {
                    levelFilter.MSOrder = (MSOrderType)level;

                    var filteredScans = _rawFile.GetFilteredScansListByScanRange(levelFilter,
                        _rawFile.RunHeader.FirstSpectrum, _rawFile.RunHeader.LastSpectrum);

                    numScans += filteredScans.Count;
                }
            }

            if (ParseInput.AllDetectors)
            {
                for (int nrI = 1; nrI < _rawFile.GetInstrumentCountOfType(Device.Pda) + 1; nrI++)
                {
                    _rawFile.SelectInstrument(Device.Pda, nrI);
                    numScans += 1 + _rawFile.RunHeader.LastSpectrum - _rawFile.RunHeader.FirstSpectrum;
                }
            }

            // Return instrument to last selected one
            if (lastSelectedInstrument.InstrumentIndex >= 1)
                _rawFile.SelectInstrument(lastSelectedInstrument.DeviceType, lastSelectedInstrument.InstrumentIndex);

            return numScans.ToString();
        }

        /// <summary>
        /// Populate the instrument configuration list
        /// </summary>
        /// <param name="firstScanNumber"></param>
        /// <param name="lastScanNumber"></param>
        /// <param name="instrumentModel"></param>
        private void PopulateInstrumentConfigurationList(int firstScanNumber, int lastScanNumber,
            CVParamType instrumentModel)
        {
            // Go over scan filters to collect all mass analyzer and ionization types
            for (int scanNumber = firstScanNumber; scanNumber <= lastScanNumber; scanNumber++)
            {
                // Get the scan filter for this scan number
                try
                {
                    var scanFilter = _rawFile.GetFilterForScanNumber(scanNumber);

                    // Add the ionization type if necessary
                    try
                    {
                        if (!_ionizationTypes.ContainsKey(scanFilter.IonizationMode))
                        {
                            _ionizationTypes.Add(scanFilter.IonizationMode,
                                OntologyMapping.IonizationTypes[scanFilter.IonizationMode]);
                        }
                    }
                    catch (Exception)
                    {
                        if (!ParseInput.IgnoreInstrumentErrors)
                        {
                            Log.ErrorFormat("Unsupported ionization mode - {0}; Use ignoreInstrumentErrors key to suppress this error", scanFilter.IonizationMode.ToString());
                            throw;
                        }
                        else
                        {
                            Log.WarnFormat("Unsupported Ionization Mode - {0}", scanFilter.IonizationMode.ToString());
                            ParseInput.NewWarn();
                        }
                    }

                    // Add the mass analyzer if necessary
                    if (!_massAnalyzers.ContainsKey(scanFilter.MassAnalyzer) &&
                        OntologyMapping.MassAnalyzerTypes.ContainsKey(scanFilter.MassAnalyzer))
                    {
                        _massAnalyzers.Add(scanFilter.MassAnalyzer, "IC" + (_massAnalyzers.Count + 1));
                    }

                }
                catch (Exception)
                {
                    if (!ParseInput.IgnoreInstrumentErrors)
                    {
                        Log.ErrorFormat("No scan filter found for the following scan {0}; Use ignoreInstrumentErrors key to suppress", scanNumber);
                        throw;
                    }
                    else
                    {
                        Log.WarnFormat("No Scan Filter found for the following scan {0}", scanNumber);
                        ParseInput.NewWarn();
                    }
                }

            }

            // Add a default analyzer if none were found
            if (_massAnalyzers.Count == 0)
            {
                _massAnalyzers.Add(MassAnalyzerType.Any, "IC1");
            }

            // InstrumentConfigurationList
            _writer.WriteStartElement("instrumentConfigurationList");
            _writer.WriteAttributeString("count", _massAnalyzers.Count.ToString());

            // Make a new instrument configuration for each analyzer
            var massAnalyzerIndex = 0;
            foreach (var massAnalyzer in _massAnalyzers)
            {
                // InstrumentConfiguration
                _writer.WriteStartElement("instrumentConfiguration");
                _writer.WriteAttributeString("id", massAnalyzer.Value);
                // ReferenceableParamGroupRef
                _writer.WriteStartElement("referenceableParamGroupRef");
                _writer.WriteAttributeString("ref", "commonInstrumentParams");
                _writer.WriteEndElement(); // referenceableParamGroupRef
                // ComponentList
                _writer.WriteStartElement("componentList");
                _writer.WriteAttributeString("count", "3");

                // Source
                _writer.WriteStartElement("source");
                _writer.WriteAttributeString("order", "1");
                if (_ionizationTypes.IsNullOrEmpty())
                {
                    _ionizationTypes.Add(IonizationModeType.Any,
                        OntologyMapping.IonizationTypes[IonizationModeType.Any]);
                }

                var index = 0;
                // Ionization type
                foreach (var ionizationType in _ionizationTypes)
                {
                    SerializeCvParam(ionizationType.Value);
                    index++;
                }

                _writer.WriteEndElement(); // source

                // Analyzer             
                _writer.WriteStartElement("analyzer");
                _writer.WriteAttributeString("order", (index + 1).ToString());
                SerializeCvParam(OntologyMapping.MassAnalyzerTypes[massAnalyzer.Key]);
                index++;
                _writer.WriteEndElement(); // analyzer

                // Detector
                _writer.WriteStartElement("detector");
                _writer.WriteAttributeString("order", (index + 1).ToString());

                // Try to map the instrument to the detector
                var detectorCvParams = OntologyMapping.GetDetectors(instrumentModel.accession);
                CVParamType detectorCvParam;
                if (massAnalyzerIndex < detectorCvParams.Count)
                {
                    detectorCvParam = detectorCvParams[massAnalyzerIndex];
                }
                else
                {
                    detectorCvParam = OntologyMapping.GetDetectors("default")[0];
                }

                SerializeCvParam(detectorCvParam);
                _writer.WriteEndElement(); // detector
                _writer.WriteEndElement(); // componentList
                _writer.WriteEndElement(); // instrumentConfiguration

                massAnalyzerIndex++;
            }

            _writer.WriteEndElement(); // instrumentConfigurationList
        }

        private void WriteStartElementWithNamespace(string elementName)
        {
            _writer.WriteStartElement(elementName, Ns);
        }

        private void WriteAttributeString(string prefix, string localName, string value)
        {
            _writer.WriteAttributeString(prefix, localName, null, value);
        }

        private void SerializeCvParam(CVParamType cvParam)
        {
            _cvParamSerializer.Serialize(_writer, cvParam, _mzMlNamespace);
        }

        private void Serialize<T>(XmlSerializer serializer, T t)
        {
            serializer.Serialize(_writer, t, _mzMlNamespace);
        }

        /// <summary>
        /// Construct the chromatogram element(s)
        /// </summary>
        /// <param name="firstScanNumber">the first scan number</param>
        /// <param name="lastScanNumber">the last scan number</param>
        /// <returns>a list of chromatograms</returns>
        private List<ChromatogramType> ConstructChromatograms()
        {
            var chromatograms = new List<ChromatogramType>();

            //common variables
            ChromatogramTraceSettings settings;
            IChromatogramData data;
            ChromatogramSignal[] trace;

            if (_rawFile.HasMsData)
            {
                // MS chromatograms
                // Reselect MS device
                _rawFile.SelectInstrument(Device.MS, 1);
                // Define the settings for getting the Base Peak chromatogram
                settings = new ChromatogramTraceSettings(TraceType.BasePeak);

                // Get the chromatogram from the RAW file. 
                data = _rawFile.GetChromatogramData(new IChromatogramSettings[] { settings }, -1, -1);

                // Split the data into the chromatograms
                trace = ChromatogramSignal.FromChromatogramData(data);

                for (var i = 0; i < trace.Length; i++)
                {
                    if (trace[i].Length > 0)
                    {
                        // CV Data for Base Peak Chromatogram
                        var chroType = new CVParamType
                        {
                            accession = "MS:1000628",
                            name = "basepeak chromatogram",
                            cvRef = "MS",
                            value = ""
                        };

                        var intensType = new CVParamType
                        {
                            accession = "MS:1000515",
                            name = "intensity array",
                            cvRef = "MS",
                            unitName = "number of counts",
                            value = "",
                            unitCvRef = "MS",
                            unitAccession = "MS:1000131"
                        };

                        var chromatogram = TraceToChromatogram(trace[i], "BasePeak_" + i.ToString(), chroType, intensType);

                        chromatograms.Add(chromatogram);
                    }
                }
            }

            // Chromatograms from other devices: UV, PDA
            if (ParseInput.AllDetectors)
            {
                for (int nrI = 1; nrI < _rawFile.GetInstrumentCountOfType(Device.Pda) + 1; nrI++)
                {
                    _rawFile.SelectInstrument(Device.Pda, nrI);

                    var instData = _rawFile.GetInstrumentData();

                    settings = new ChromatogramTraceSettings(TraceType.TotalAbsorbance);

                    data = _rawFile.GetChromatogramData(new IChromatogramSettings[] {settings}, -1, -1);

                    trace = ChromatogramSignal.FromChromatogramData(data);

                    for (var i = 0; i < trace.Length; i++)
                    {
                        // CV Data for Total Absorbance Chromatogram
                        var chroType = OntologyMapping.GetChromatogramType("absorption");
                        var intensType = OntologyMapping.GetDataArrayType("absorption");
                        intensType.value = instData.Units.ToString();

                        var chromatogram = TraceToChromatogram(trace[i],
                            String.Format("PDA#{0}_TotalAbsorbance_{1}", nrI, i),
                            chroType, intensType);

                        chromatograms.Add(chromatogram);
                    }
                }

                for (int nrI = 1; nrI < _rawFile.GetInstrumentCountOfType(Device.UV) + 1; nrI++)
                {
                    _rawFile.SelectInstrument(Device.UV, nrI);

                    var instData = _rawFile.GetInstrumentData();

                    for (int channel = 0; channel < instData.ChannelLabels.Length; channel++)
                    {
                        var channelName = instData.ChannelLabels[channel];

                        settings = new ChromatogramTraceSettings(TraceType.StartUVChromatogramTraces + channel + 1);

                        data = _rawFile.GetChromatogramData(new IChromatogramSettings[] {settings}, -1, -1);

                        trace = ChromatogramSignal.FromChromatogramData(data);

                        for (var i = 0; i < trace.Length; i++)
                        {
                            // CV Data for Absorbance Chromatogram
                            var chroType = OntologyMapping.GetChromatogramType("absorption");
                            var intensType = OntologyMapping.GetDataArrayType("absorption");
                            intensType.value = instData.Units.ToString();
                            
                            var chromatogram = TraceToChromatogram(trace[i],
                                String.Format("UV#{0}_{1}_{2}", nrI, channelName, i),
                                chroType, intensType);

                            chromatograms.Add(chromatogram);
                        }
                    }
                }

                //Chromatograms from (MS)Analog devices: Pressure, FID, etc
                foreach (var deviceType in new Device[2] { Device.Analog, Device.MSAnalog })
                {
                    var channelNameIndex = 0;
                    for (int nrI = 1; nrI < _rawFile.GetInstrumentCountOfType(deviceType) + 1; nrI++)
                    {
                        _rawFile.SelectInstrument(deviceType, nrI);

                        var instData = _rawFile.GetInstrumentData();

                        for (int channel = 0; channel < instData.ChannelLabels.Length; channel++)
                        {
                            var channelName = instData.ChannelLabels[channel];
                            if (channelName.IsNullOrEmpty())
                            {
                                channelName = $"Channel{channelNameIndex++}";
                            }

                            settings = new ChromatogramTraceSettings(TraceType.StartAnalogChromatogramTraces + channel + 1);
                            data = _rawFile.GetChromatogramData(new IChromatogramSettings[] { settings }, -1, -1);
                            trace = ChromatogramSignal.FromChromatogramData(data);

                            for (var i = 0; i < trace.Length; i++)
                            {
                                //Default data type
                                var chroType = OntologyMapping.GetChromatogramType("unknown");
                                var intensType = OntologyMapping.GetDataArrayType("unknown");
                                
                                if (channelName.ToLower().Contains("pressure"))
                                {
                                    chroType = OntologyMapping.GetChromatogramType("pressure");
                                    intensType = OntologyMapping.GetDataArrayType("pressure");
                                }
                                else if (channelName.ToLower().Contains("flow"))
                                {
                                    chroType = OntologyMapping.GetChromatogramType("flow");
                                    intensType = OntologyMapping.GetDataArrayType("flow");
                                }
                                else if (channelName.ToLower().Contains("fid"))
                                {
                                    //FID is ion current type
                                    chroType = OntologyMapping.GetChromatogramType("current");
                                    intensType = OntologyMapping.GetDataArrayType("intensity");
                                }

                                var chromatogram = TraceToChromatogram(trace[i],
                                    String.Format("{0}#{1}_{2}_{3}", deviceType.ToString(), nrI, channelName.Replace(" ", "_"), i),
                                    chroType, intensType);

                                chromatograms.Add(chromatogram);
                            }
                        }
                    }
                }
                
            }

            return chromatograms;
        }

        private ChromatogramType TraceToChromatogram(ChromatogramSignal trace, string chromatogramId,
            CVParamType chromatogramType, CVParamType intensityType)
        {
            var binaryData = new List<BinaryDataArrayType>();

            var chromatogram = new ChromatogramType
            {
                index = String.Empty, //index will be overwritten during serialization
                id = chromatogramId,
                defaultArrayLength = 0,
                binaryDataArrayList = new BinaryDataArrayListType
                {
                    count = "2",
                    binaryDataArray = new BinaryDataArrayType[2]
                },
                cvParam = new CVParamType[1]
            };

            chromatogram.cvParam[0] = chromatogramType;

            // Chromatogram times
            if (!trace.Times.IsNullOrEmpty())
            {
                // Set the chromatogram default array length
                chromatogram.defaultArrayLength = trace.Times.Count;

                var timesBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(trace.Times)
                            : GetZLib64BitArray(trace.Times)
                    };
                timesBinaryData.encodedLength =
                    (4 * Math.Ceiling((double) timesBinaryData
                        .binary.Length / 3)).ToString();
                var timesBinaryDataCvParams = new List<CVParamType>
                {
                    OntologyMapping.GetDataArrayType("time"),
                    new CVParamType
                    {
                        accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""
                    }
                };
                if (!ParseInput.NoZlibCompression)
                {
                    timesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000574",
                            name = "zlib compression",
                            cvRef = "MS",
                            value = ""
                        });
                }
                else
                {
                    timesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000576",
                            name = "no compression",
                            cvRef = "MS",
                            value = ""
                        });
                }

                timesBinaryData.cvParam = timesBinaryDataCvParams.ToArray();

                binaryData.Add(timesBinaryData);
            }

            // Chromatogram intensities                    
            if (!trace.Intensities.IsNullOrEmpty())
            {
                // Set the spectrum default array length if necessary
                // Is it necessary?
                if (chromatogram.defaultArrayLength == 0)
                {
                    chromatogram.defaultArrayLength = trace.Intensities.Count;
                }

                var intensitiesBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(trace.Intensities)
                            : GetZLib64BitArray(trace.Intensities)
                    };
                intensitiesBinaryData.encodedLength =
                    (4 * Math.Ceiling((double) intensitiesBinaryData
                        .binary.Length / 3)).ToString();
                var intensitiesBinaryDataCvParams = new List<CVParamType>
                {
                    intensityType,
                    new CVParamType
                    {
                        accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""
                    }
                };
                if (!ParseInput.NoZlibCompression)
                {
                    intensitiesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000574",
                            name = "zlib compression",
                            cvRef = "MS",
                            value = ""
                        });
                }
                else
                {
                    intensitiesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000576",
                            name = "no compression",
                            cvRef = "MS",
                            value = ""
                        });
                }

                intensitiesBinaryData.cvParam = intensitiesBinaryDataCvParams.ToArray();

                binaryData.Add(intensitiesBinaryData);
            }

            if (!binaryData.IsNullOrEmpty())
            {
                chromatogram.binaryDataArrayList = new BinaryDataArrayListType
                {
                    count = binaryData.Count.ToString(),
                    binaryDataArray = binaryData.ToArray()
                };
            }

            return chromatogram;
        }

        /// <summary>
        /// Construct a spectrum element for the given scan
        /// </summary>
        /// <param name="scanNumber">the scan number</param>
        /// <returns>The SpectrumType object</returns>
        private SpectrumType ConstructMSSpectrum(int scanNumber)
        {
            //General scan information
            var scanStats = _rawFile.GetScanStatsForScanNumber(scanNumber);

            // Get the scan filter for this scan number
            var scanFilter = _rawFile.GetFilterForScanNumber(scanNumber);

            // Get scan ms level
            var msLevel = (int)scanFilter.MSOrder;

            // Get the scan event for this scan number
            var scanEvent = _rawFile.GetScanEventForScanNumber(scanNumber);
            var spectrum = new SpectrumType
            {
                id = ConstructSpectrumTitle((int)Device.MS, 1, scanNumber),
                defaultArrayLength = 0
            };

            // Keep the CV params in a list and convert to array afterwards
            var spectrumCvParams = new List<CVParamType>();

            // Keep user params in a list and convert to array afterwards
            var spectrumUserParams = new List<UserParamType>();

            // Trailer extra data list
            ScanTrailer trailerData;

            try
            {
                trailerData = new ScanTrailer(_rawFile.GetTrailerExtraInformation(scanNumber));
            }
            catch (Exception ex)
            {
                Log.WarnFormat("Cannot load trailer infromation for scan {0} due to following exception\n{1}", scanNumber, ex.Message);
                ParseInput.NewWarn();
                trailerData = new ScanTrailer();
            }

            int? charge = trailerData.AsPositiveInt("Charge State:");
            double? monoisotopicMz = trailerData.AsDouble("Monoisotopic M/Z:");
            double? ionInjectionTime = trailerData.AsDouble("Ion Injection Time (ms):");
            double? isolationWidth = trailerData.AsDouble("MS" + msLevel + " Isolation Width:");
            double? FAIMSCV = null;
            if (trailerData.AsBool("FAIMS Voltage On:").GetValueOrDefault(false))
                FAIMSCV = trailerData.AsDouble("FAIMS CV:");

            List<double> SPSMasses = new List<double>();
            //tune version < 3
            if (trailerData.Has("SPS Mass 1:"))
            {
                foreach (var label in trailerData.MatchKeys(_spSentry))
                {
                    var mass = trailerData.AsDouble(label).GetValueOrDefault(0);
                    if (mass > 0) SPSMasses.Add((double)mass); //zero means mass does not exist
                }
            }

            //tune version == 3
            if (trailerData.Has("SPS Masses:"))
            {
                foreach (var labelvalue in trailerData.MatchValues(_spSentry3))
                {
                    foreach (var mass in labelvalue.Trim()
                        .Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        SPSMasses.Add(double.Parse(mass));
                    }
                }
            }

            // Construct and set the scan list element of the spectrum
            var scanListType = ConstructScanList(scanNumber, scanStats, scanFilter, scanEvent, monoisotopicMz,
                ionInjectionTime);
            spectrum.scanList = scanListType;

            if (msLevel == 1)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    accession = "MS:1000579",
                    cvRef = "MS",
                    name = "MS1 spectrum",
                    value = ""
                });

                spectrumCvParams.Add(new CVParamType
                {
                    name = "ms level",
                    accession = "MS:1000511",
                    value = msLevel.ToString(),
                    cvRef = "MS"
                });
            }
            else
            {
                if (msLevel > 1)
                {
                    spectrumCvParams.Add(new CVParamType
                    {
                        accession = "MS:1000580",
                        cvRef = "MS",
                        name = "MSn spectrum",
                        value = ""
                    });

                    spectrumCvParams.Add(new CVParamType
                    {
                        name = "ms level",
                        accession = "MS:1000511",
                        value = msLevel.ToString(),
                        cvRef = "MS"
                    });
                }
                else if (msLevel == (int)MSOrderType.Par)
                {
                    spectrumCvParams.Add(new CVParamType
                    {
                        accession = "MS:1000341",
                        cvRef = "MS",
                        name = "precursor ion spectrum",
                        value = ""
                    });
                }
                else if (msLevel == (int)MSOrderType.Nl)
                {
                    spectrumCvParams.Add(new CVParamType
                    {
                        accession = "MS:1000326",
                        cvRef = "MS",
                        name = "constant neutral loss spectrum",
                        value = ""
                    });
                }
                else if (msLevel == (int)MSOrderType.Ng)
                {
                    spectrumCvParams.Add(new CVParamType
                    {
                        accession = "MS:1000325",
                        cvRef = "MS",
                        name = "constant neutral gain spectrum",
                        value = ""
                    });
                }
                else
                {
                    throw new ArgumentOutOfRangeException($"Unknown msLevel: {msLevel}");
                }

                if (msLevel == (int)MSOrderType.Ng)
                {
                    // Neutral loss/gain spectra do not have precursor information
                    spectrum.productList = ConstructProductList(scanNumber, scanEvent, out double neutralgain);
                    spectrumUserParams.Add(new UserParamType
                    {
                        name = "neutral gain",
                        type = "xsd:float",
                        value = neutralgain.ToString(),
                        unitAccession = "MS:1000040",
                        unitCvRef = "MS",
                        unitName = "m/z"
                    });
                }
                else if (msLevel == (int)MSOrderType.Nl)
                {
                    spectrum.productList = ConstructProductList(scanNumber, scanEvent, out double neutralloss);
                    spectrumUserParams.Add(new UserParamType
                    {
                        name = "neutral loss",
                        type = "xsd:float",
                        value = neutralloss.ToString(),
                        unitAccession = "MS:1000040",
                        unitCvRef = "MS",
                        unitName = "m/z"
                    });
                }
                else
                { 
                    var scanNode = GetScanNode(scanNumber);
                    PrecursorType[] builtPrecursors = Array.Empty<PrecursorType>();

                    // Failures while resolving precursors were already reported by the graph builder
                    if (!scanNode.IsFallback)
                    {
                        try
                        {
                            // Construct and set the precursor list element of the spectrum
                            spectrum.precursorList =
                                ConstructPrecursorList(scanNode, scanEvent, charge, monoisotopicMz, isolationWidth,
                                    SPSMasses);

                            //save precursor information for later reference
                            builtPrecursors = spectrum.precursorList.precursor;
                        }
                        catch (Exception e)
                        {
                            var extra = (e.InnerException is null) ? "" : $"\n{e.InnerException.StackTrace}";

                            Log.Warn($"Failed creating precursor list for scan# {scanNumber} - precursor information for this and dependent scans will be empty\nException details:{e.Message}\n{e.StackTrace}\n{extra}");
                            ParseInput.NewWarn();
                        }
                    }

                    _precursorLists[scanNumber] = builtPrecursors;
                }
            }

            // Scan polarity            
            var polarityType = scanFilter.Polarity;
            switch (polarityType)
            {
                case PolarityType.Positive:
                    spectrumCvParams.Add(new CVParamType
                    {
                        accession = "MS:1000130",
                        cvRef = "MS",
                        name = "positive scan",
                        value = ""
                    });
                    break;
                case PolarityType.Negative:
                    spectrumCvParams.Add(new CVParamType
                    {
                        accession = "MS:1000129",
                        cvRef = "MS",
                        name = "negative scan",
                        value = ""
                    });
                    break;
                case PolarityType.Any:
                    break;
                default:
                    throw new ArgumentOutOfRangeException("PolarityType is Unknown");
            }

            // Total ion current
            spectrumCvParams.Add(new CVParamType
            {
                name = "total ion current",
                accession = "MS:1000285",
                value = scanStats.TIC.ToString(),
                cvRef = "MS"
            });

            // FAIMS
            if (FAIMSCV != null)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "FAIMS compensation voltage",
                    accession = "MS:1001581",
                    value = FAIMSCV.ToString(),
                    cvRef = "MS"
                });
            }

            MZData mzData;
            double? lowestObservedMz = null;
            double? highestObservedMz = null;

            // Get each mz data for scan
            try
            {
                mzData = ReadMZData(_rawFile, scanEvent, scanNumber,
                    !ParseInput.NoPeakPicking.Contains((int)scanFilter.MSOrder), //requestCentroidedData
                    ParseInput.ChargeData, //requestChargeData
                    ParseInput.NoiseData); //requestNoiseData
            }
            catch (Exception ex)
            {
                Log.ErrorFormat("Failed reading mz data for scan #{0} due to following exception: {1}\nMZ data will be empty", scanNumber, ex.Message);
                Log.DebugFormat("{0}\n{1}", ex.StackTrace, ex.InnerException);
                ParseInput.NewError();

                mzData = new MZData
                {
                    basePeakMass = null,
                    basePeakIntensity = null,
                    masses = Array.Empty<double>(),
                    intensities = Array.Empty<double>(),
                    charges = Array.Empty<double>(),
                    baselineData = Array.Empty<double>(),
                    noiseData = Array.Empty<double>(),
                    massData = Array.Empty<double>(),
                    isCentroided = false
                };
            }

            //read centroid flag
            if (mzData.isCentroided)
            {
                //Spectrum will be centroided
                spectrumCvParams.Add(new CVParamType
                {
                    accession = "MS:1000127",
                    cvRef = "MS",
                    name = "centroid spectrum",
                    value = ""
                });
            }
            else
            {
                spectrumCvParams.Add(new CVParamType
                {
                    accession = "MS:1000128",
                    cvRef = "MS",
                    name = "profile spectrum",
                    value = ""
                });
            }

            // Calculate mz data limits
            if (mzData.masses != null && mzData.masses.Length > 0)
            {
                lowestObservedMz = mzData.masses[0];
                highestObservedMz = mzData.masses[mzData.masses.Length - 1];
            }

            // Base peak m/z
            if (mzData.basePeakMass.HasValue)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "base peak m/z",
                    accession = "MS:1000504",
                    value = mzData.basePeakMass.Value.ToString(),
                    unitCvRef = "MS",
                    unitName = "m/z",
                    unitAccession = "MS:1000040",
                    cvRef = "MS"
                });
            }

            // Base peak intensity
            if (mzData.basePeakIntensity.HasValue)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "base peak intensity",
                    accession = "MS:1000505",
                    value = mzData.basePeakIntensity.Value.ToString(),
                    unitCvRef = "MS",
                    unitName = "number of detector counts",
                    unitAccession = "MS:1000131",
                    cvRef = "MS"
                });
            }

            // Lowest observed mz
            if (lowestObservedMz.HasValue)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "lowest observed m/z",
                    accession = "MS:1000528",
                    value = lowestObservedMz.Value.ToString(),
                    unitCvRef = "MS",
                    unitAccession = "MS:1000040",
                    unitName = "m/z",
                    cvRef = "MS"
                });
            }

            // Highest observed mz
            if (highestObservedMz.HasValue)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "highest observed m/z",
                    accession = "MS:1000527",
                    value = highestObservedMz.Value.ToString(),
                    unitAccession = "MS:1000040",
                    unitName = "m/z",
                    unitCvRef = "MS",
                    cvRef = "MS"
                });
            }

            // Add the CV params to the spectrum
            spectrum.cvParam = spectrumCvParams.ToArray();
            // Add user params to the spectrum
            spectrum.userParam = spectrumUserParams.ToArray();

            // Binary data array list
            var binaryData = new List<BinaryDataArrayType>();

            // M/Z Data
            if (mzData.masses != null)
            {
                // Set the spectrum default array length
                spectrum.defaultArrayLength = mzData.masses.Length;

                if (mzData.masses.Length == 0)
                {
                    Log.WarnFormat("Spectrum #{0} has no m/z data", scanNumber);
                    ParseInput.NewWarn();
                }

                var massesBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(mzData.masses)
                            : GetZLib64BitArray(mzData.masses)
                    };
                massesBinaryData.encodedLength =
                    (4 * Math.Ceiling((double) massesBinaryData
                        .binary.Length / 3)).ToString();
                var massesBinaryDataCvParams = new List<CVParamType>
                {
                    new CVParamType
                    {
                        accession = "MS:1000514",
                        name = "m/z array",
                        cvRef = "MS",
                        unitName = "m/z",
                        value = "",
                        unitCvRef = "MS",
                        unitAccession = "MS:1000040"
                    },
                    new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                };

                if (!ParseInput.NoZlibCompression)
                {
                    massesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000574",
                            name = "zlib compression",
                            cvRef = "MS",
                            value = ""
                        });
                }
                else
                {
                    massesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000576",
                            name = "no compression",
                            cvRef = "MS",
                            value = ""
                        });
                }

                massesBinaryData.cvParam = massesBinaryDataCvParams.ToArray();

                binaryData.Add(massesBinaryData);
            }

            // Intensity Data
            if (mzData.masses != null && mzData.intensities != null)
            {
                // Set the spectrum default array length if necessary
                if (spectrum.defaultArrayLength == 0)
                {
                    spectrum.defaultArrayLength = mzData.intensities.Length;
                }

                var intensitiesBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(mzData.intensities)
                            : GetZLib64BitArray(mzData.intensities)
                    };
                intensitiesBinaryData.encodedLength =
                    (4 * Math.Ceiling((double) intensitiesBinaryData
                        .binary.Length / 3)).ToString();
                var intensitiesBinaryDataCvParams = new List<CVParamType>
                {
                    new CVParamType
                    {
                        accession = "MS:1000515",
                        name = "intensity array",
                        cvRef = "MS",
                        unitCvRef = "MS",
                        unitAccession = "MS:1000131",
                        unitName = "number of counts",
                        value = ""
                    },
                    new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                };
                if (!ParseInput.NoZlibCompression)
                {
                    intensitiesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000574",
                            name = "zlib compression",
                            cvRef = "MS",
                            value = ""
                        });
                }
                else
                {
                    intensitiesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000576",
                            name = "no compression",
                            cvRef = "MS",
                            value = ""
                        });
                }

                intensitiesBinaryData.cvParam = intensitiesBinaryDataCvParams.ToArray();

                binaryData.Add(intensitiesBinaryData);
            }

            // Optional Charge Data
            if (ParseInput.ChargeData && mzData.masses != null && mzData.charges != null)
            {
                var chargesBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(mzData.charges)
                            : GetZLib64BitArray(mzData.charges)
                    };
                chargesBinaryData.encodedLength =
                    (4 * Math.Ceiling((double)chargesBinaryData
                        .binary.Length / 3)).ToString();

                var chargesBinaryDataCvParams = new List<CVParamType>
                {
                    new CVParamType
                    {
                        accession = "MS:1000516",
                        name = "charge array",
                        cvRef = "MS",
                        value = ""
                    },
                    new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                };

                if (!ParseInput.NoZlibCompression)
                {
                    chargesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000574",
                            name = "zlib compression",
                            cvRef = "MS",
                            value = ""
                        });
                }
                else
                {
                    chargesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000576",
                            name = "no compression",
                            cvRef = "MS",
                            value = ""
                        });
                }

                chargesBinaryData.cvParam = chargesBinaryDataCvParams.ToArray();

                binaryData.Add(chargesBinaryData);
            }

            // Include optional noise data
            if (ParseInput.NoiseData)
            {
                // Noise Data
                if ((mzData.baselineData != null) && (mzData.noiseData != null) && (mzData.massData != null))
                {
                    // Set the spectrum default array length if necessary
                    if (spectrum.defaultArrayLength == 0)
                    {
                        spectrum.defaultArrayLength = mzData.noiseData.Length;
                    }

                    var baselineBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(mzData.baselineData)
                            : GetZLib64BitArray(mzData.baselineData)
                    };
                    baselineBinaryData.encodedLength =
                        (4 * Math.Ceiling((double)baselineBinaryData
                            .binary.Length / 3)).ToString();

                    var baselineBinaryDataCvParams = new List<CVParamType>
                    {
                        new CVParamType
                        {
                            accession = "MS:1002745",
                            name = "sampled noise baseline array",
                            cvRef = "MS",
                            value = ""
                        },
                        new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                    };

                    if (!ParseInput.NoZlibCompression)
                    {
                        baselineBinaryDataCvParams.Add(
                            new CVParamType
                            {
                                accession = "MS:1000574",
                                name = "zlib compression",
                                cvRef = "MS",
                                value = ""
                            });
                    }
                    else
                    {
                        baselineBinaryDataCvParams.Add(
                            new CVParamType
                            {
                                accession = "MS:1000576",
                                name = "no compression",
                                cvRef = "MS",
                                value = ""
                            });
                    }

                    baselineBinaryData.cvParam = baselineBinaryDataCvParams.ToArray();

                    binaryData.Add(baselineBinaryData);

                    var noiseBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(mzData.noiseData)
                            : GetZLib64BitArray(mzData.noiseData)
                    };
                    noiseBinaryData.encodedLength =
                        (4 * Math.Ceiling((double)noiseBinaryData
                            .binary.Length / 3)).ToString();

                    var noiseBinaryDataCvParams = new List<CVParamType>
                    {
                        new CVParamType
                        {
                            accession = "MS:1002744",
                            name = "sampled noise intensity array",
                            cvRef = "MS",
                            unitCvRef = "MS",
                            unitAccession = "MS:1000131",
                            unitName = "number of detector counts",
                            value = ""
                        },
                        new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                    };


                    if (!ParseInput.NoZlibCompression)
                    {
                        noiseBinaryDataCvParams.Add(
                            new CVParamType
                            {
                                accession = "MS:1000574",
                                name = "zlib compression",
                                cvRef = "MS",
                                value = ""
                            });
                    }
                    else
                    {
                        noiseBinaryDataCvParams.Add(
                            new CVParamType
                            {
                                accession = "MS:1000576",
                                name = "no compression",
                                cvRef = "MS",
                                value = ""
                            });
                    }

                    noiseBinaryData.cvParam = noiseBinaryDataCvParams.ToArray();

                    binaryData.Add(noiseBinaryData);

                    var massBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(mzData.massData)
                            : GetZLib64BitArray(mzData.massData)
                    };
                    massBinaryData.encodedLength =
                        (4 * Math.Ceiling((double)massBinaryData
                            .binary.Length / 3)).ToString();

                    var massBinaryDataCvParams = new List<CVParamType>
                    {
                        new CVParamType
                        {
                            accession = "MS:1002743",
                            name = "sampled noise m/z array",
                            cvRef = "MS",
                            unitCvRef = "MS",
                            unitAccession = "MS:1000040",
                            unitName = "m/z",
                            value = ""
                        },
                        new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                    };


                    if (!ParseInput.NoZlibCompression)
                    {
                        massBinaryDataCvParams.Add(
                            new CVParamType
                            {
                                accession = "MS:1000574",
                                name = "zlib compression",
                                cvRef = "MS",
                                value = ""
                            });
                    }
                    else
                    {
                        massBinaryDataCvParams.Add(
                            new CVParamType
                            {
                                accession = "MS:1000576",
                                name = "no compression",
                                cvRef = "MS",
                                value = ""
                            });
                    }

                    massBinaryData.cvParam = massBinaryDataCvParams.ToArray();

                    binaryData.Add(massBinaryData);
                }
            }

            if (!binaryData.IsNullOrEmpty())
            {
                spectrum.binaryDataArrayList = new BinaryDataArrayListType
                {
                    count = binaryData.Count.ToString(),
                    binaryDataArray = binaryData.ToArray()
                };
            }

            return spectrum;
        }

        private ProductListType ConstructProductList(int scanNumber, IScanEvent scanEvent, out double neutral)
        {
            IReaction reaction = null;
            
            reaction = scanEvent.GetReaction(0);

            double? isolationWidth = reaction.IsolationWidth;
            if (isolationWidth < 0) isolationWidth = null;

            neutral = reaction.PrecursorMass;

            var product = new ProductType();

            if (isolationWidth != null)
            { 
                product.isolationWindow =
                    new ParamGroupType
                    {
                        cvParam = new CVParamType[2]
                    };

                var offset = isolationWidth.Value / 2 + reaction.IsolationWidthOffset;
                product.isolationWindow.cvParam[0] =
                    new CVParamType
                    {
                        accession = "MS:1000828",
                        name = "isolation window lower offset",
                        value = (isolationWidth.Value - offset).ToString(),
                        cvRef = "MS",
                        unitCvRef = "MS",
                        unitAccession = "MS:1000040",
                        unitName = "m/z"
                    };
                product.isolationWindow.cvParam[1] =
                    new CVParamType
                    {
                        accession = "MS:1000829",
                        name = "isolation window upper offset",
                        value = offset.ToString(),
                        cvRef = "MS",
                        unitCvRef = "MS",
                        unitAccession = "MS:1000040",
                        unitName = "m/z"
                    };
            }

            return new ProductListType
            {
                count = "1",
                product = new ProductType[] { product }
            };
        }

        private SpectrumType ConstructPDASpectrum(int scanNumber, int instrumentNumber)
        {
            // Get each scan from the RAW file
            var scan = Scan.FromFile(_rawFile, scanNumber);

            var spectrum = new SpectrumType
            {
                id = ConstructSpectrumTitle((int) Device.Pda, instrumentNumber, scanNumber),
                defaultArrayLength = 0
            };

            // Keep the CV params in a list and convert to array afterwards
            var spectrumCvParams = new List<CVParamType>
            {
                new CVParamType
                {
                    name = "electromagnetic radiation spectrum",
                    accession = "MS:1000804",
                    value = String.Empty,
                    cvRef = "MS"
                }
            };

            // Construct and set the scan list element of the spectrum
            var scanListType = ConstructScanList(scanNumber, scan);
            spectrum.scanList = scanListType;

            // Scan data
            double? basePeakPosition = null;
            double? basePeakIntensity = null;
            double? lowestPosition = null;
            double? highestPosition = null;
            double[] positions = null;
            double[] intensities = null;


            basePeakPosition = scan.ScanStatistics.BasePeakMass;
            basePeakIntensity = scan.ScanStatistics.BasePeakIntensity;

            if (scan.SegmentedScan.Positions.Length > 0)
            {
                lowestPosition = scan.SegmentedScan.Positions[0];
                highestPosition = scan.SegmentedScan.Positions[scan.SegmentedScan.Positions.Length - 1];
                positions = scan.SegmentedScan.Positions;
                intensities = scan.SegmentedScan.Intensities;
            }


            // Base peak m/z
            if (basePeakPosition != null)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "base peak m/z",
                    accession = "MS:1000504",
                    value = basePeakPosition.Value.ToString(),
                    unitCvRef = "MS",
                    unitName = "m/z",
                    unitAccession = "MS:1000040",
                    cvRef = "MS"
                });
            }

            // Base peak intensity
            if (basePeakIntensity != null)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "base peak intensity",
                    accession = "MS:1000505",
                    value = basePeakIntensity.Value.ToString(),
                    unitCvRef = "MS",
                    unitName = "number of detector counts",
                    unitAccession = "MS:1000131",
                    cvRef = "MS"
                });
            }

            // Lowest observed wavelength
            if (lowestPosition != null)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "lowest observed wavelength",
                    accession = "MS:1000619",
                    value = lowestPosition.Value.ToString(),
                    unitCvRef = "MS",
                    unitAccession = "UO:0000018",
                    unitName = "nanometer",
                    cvRef = "UO"
                });
            }

            // Highest observed wavelength
            if (highestPosition != null)
            {
                spectrumCvParams.Add(new CVParamType
                {
                    name = "highest observed wavelength",
                    accession = "MS:1000618",
                    value = highestPosition.Value.ToString(),
                    unitAccession = "UO:0000018",
                    unitName = "nanometer",
                    unitCvRef = "UO",
                    cvRef = "MS"
                });
            }

            // Add the CV params to the spectrum
            spectrum.cvParam = spectrumCvParams.ToArray();

            // Binary data array list
            var binaryData = new List<BinaryDataArrayType>();

            // Spectral data
            if (!positions.IsNullOrEmpty())
            {
                // Set the spectrum default array length
                spectrum.defaultArrayLength = positions.Length;

                var positionsBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression ? Get64BitArray(positions) : GetZLib64BitArray(positions)
                    };
                positionsBinaryData.encodedLength =
                    (4 * Math.Ceiling((double) positionsBinaryData
                        .binary.Length / 3)).ToString();
                var positionsBinaryDataCvParams = new List<CVParamType>
                {
                    new CVParamType
                    {
                        accession = "MS:1000617",
                        name = "wavelength array",
                        cvRef = "MS",
                        unitName = "nanometer",
                        value = "",
                        unitCvRef = "UO",
                        unitAccession = "UO:0000018"
                    },
                    new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                };
                if (!ParseInput.NoZlibCompression)
                {
                    positionsBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000574",
                            name = "zlib compression",
                            cvRef = "MS",
                            value = ""
                        });
                }
                else
                {
                    positionsBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000576",
                            name = "no compression",
                            cvRef = "MS",
                            value = ""
                        });
                }

                positionsBinaryData.cvParam = positionsBinaryDataCvParams.ToArray();

                binaryData.Add(positionsBinaryData);
            }

            // Intensity Data
            if (!intensities.IsNullOrEmpty())
            {
                // Set the spectrum default array length if necessary
                if (spectrum.defaultArrayLength == 0)
                {
                    spectrum.defaultArrayLength = intensities.Length;
                }

                var intensitiesBinaryData =
                    new BinaryDataArrayType
                    {
                        binary = ParseInput.NoZlibCompression
                            ? Get64BitArray(intensities)
                            : GetZLib64BitArray(intensities)
                    };
                intensitiesBinaryData.encodedLength =
                    (4 * Math.Ceiling((double) intensitiesBinaryData
                        .binary.Length / 3)).ToString();
                var intensitiesBinaryDataCvParams = new List<CVParamType>
                {
                    new CVParamType
                    {
                        accession = "MS:1000515",
                        name = "intensity array",
                        cvRef = "MS",
                        unitCvRef = "UO",
                        unitAccession = "UO:0000269",
                        unitName = "absorbance unit",
                        value = ""
                    },
                    new CVParamType {accession = "MS:1000523", name = "64-bit float", cvRef = "MS", value = ""}
                };
                if (!ParseInput.NoZlibCompression)
                {
                    intensitiesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000574",
                            name = "zlib compression",
                            cvRef = "MS",
                            value = ""
                        });
                }
                else
                {
                    intensitiesBinaryDataCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000576",
                            name = "no compression",
                            cvRef = "MS",
                            value = ""
                        });
                }

                intensitiesBinaryData.cvParam = intensitiesBinaryDataCvParams.ToArray();

                binaryData.Add(intensitiesBinaryData);
            }

            if (!binaryData.IsNullOrEmpty())
            {
                spectrum.binaryDataArrayList = new BinaryDataArrayListType
                {
                    count = binaryData.Count.ToString(),
                    binaryDataArray = binaryData.ToArray()
                };
            }

            return spectrum;
        }

        /// <summary>
        /// Populate the precursor list element
        /// </summary>
        /// <param name="scanNode">graph node of the scan (parent scan and the first reaction index)</param>
        /// <param name="scanEvent">the scan event</param>
        /// <param name="charge">the charge from trailer</param>
        /// <param name="monoisotopicMz">the monoisotopic m/z value from trailer</param>
        /// <param name="isolationWidth">the isolation width value from trailer</param>
        /// <param name="SPSMasses">List of masses selected for SPS</param>
        /// <returns>the precursor list</returns>
        private PrecursorListType ConstructPrecursorList(ScanNode scanNode, IScanEventBase scanEvent, int? charge,
            double? monoisotopicMz, double? isolationWidth, List<double> SPSMasses)
        {
            List<PrecursorType> precursors = new List<PrecursorType>();

            var precursorScanNumber = scanNode.ParentScan;

            // Get precursors from earlier levels
            if (!_precursorLists.TryGetValue(precursorScanNumber, out var prevPrecursors))
            {
                prevPrecursors = Array.Empty<PrecursorType>();
            }

            string spectrumRef = null;
            int msLevel = (int)scanEvent.MSOrder;
            IReaction reaction = null;
            var precursorMz = 0.0;
            var reactionCount = scanNode.FirstReactionIndex;

            reaction = scanEvent.GetReaction(reactionCount);

            //if isolation width was not found in the trailer, try to get one from the reaction
            if (isolationWidth == null) isolationWidth = reaction.IsolationWidth;
            if (isolationWidth < 0) isolationWidth = null;

            precursorMz = reaction.PrecursorMass;

            if (precursorScanNumber > 0)
            {
                spectrumRef = ConstructSpectrumTitle((int)Device.MS, 1, precursorScanNumber);
            }

            var precursor = new PrecursorType
            {
                selectedIonList =
                    new SelectedIonListType {count = "1", selectedIon = new ParamGroupType[1]},
                spectrumRef = spectrumRef
            };

            precursor.selectedIonList.selectedIon[0] = new ParamGroupType();

            // Selected ion MZ
            var selectedIonMz = CalculateSelectedIonMz(reaction, monoisotopicMz, isolationWidth);
            var ionCvParams = new List<CVParamType>
            {
                new CVParamType
                {
                    name = "selected ion m/z",
                    value = selectedIonMz.ToString(),
                    accession = "MS:1000744",
                    cvRef = "MS",
                    unitCvRef = "MS",
                    unitAccession = "MS:1000040",
                    unitName = "m/z"
                }
            };

            if (charge != null)
            {
                ionCvParams.Add(new CVParamType
                {
                    name = "charge state",
                    value = charge.ToString(),
                    accession = "MS:1000041",
                    cvRef = "MS"
                });
            }

            if (selectedIonMz > ZeroDelta && precursorScanNumber > 0)
            {
                var selectedIonIntensity = CalculatePrecursorPeakIntensity(_rawFile, precursorScanNumber, reaction.PrecursorMass, isolationWidth,
                    ParseInput.NoPeakPicking.Contains(msLevel - 1));

                ionCvParams.Add(new CVParamType
                {
                    name = "peak intensity",
                    value = selectedIonIntensity.ToString(),
                    accession = "MS:1000042",
                    cvRef = "MS",
                    unitAccession = "MS:1000131",
                    unitCvRef = "MS",
                    unitName = "number of detector counts"
                });
            }

            precursor.selectedIonList.selectedIon[0].cvParam = ionCvParams.ToArray();

            precursor.isolationWindow =
                new ParamGroupType
                {
                    cvParam = new CVParamType[3]
                };

            precursor.isolationWindow.cvParam[0] =
                new CVParamType
                {
                    accession = "MS:1000827",
                    name = "isolation window target m/z",
                    value = precursorMz.ToString(),
                    cvRef = "MS",
                    unitCvRef = "MS",
                    unitAccession = "MS:1000040",
                    unitName = "m/z"
                };
            if (isolationWidth != null)
            {
                var offset = isolationWidth.Value / 2 + reaction.IsolationWidthOffset;
                precursor.isolationWindow.cvParam[1] =
                    new CVParamType
                    {
                        accession = "MS:1000828",
                        name = "isolation window lower offset",
                        value = (isolationWidth.Value - offset).ToString(),
                        cvRef = "MS",
                        unitCvRef = "MS",
                        unitAccession = "MS:1000040",
                        unitName = "m/z"
                    };
                precursor.isolationWindow.cvParam[2] =
                    new CVParamType
                    {
                        accession = "MS:1000829",
                        name = "isolation window upper offset",
                        value = offset.ToString(),
                        cvRef = "MS",
                        unitCvRef = "MS",
                        unitAccession = "MS:1000040",
                        unitName = "m/z"
                    };
            }

            // Activation            
            var activationCvParams = new List<CVParamType>();
            if (reaction != null)
            {
                if (reaction.CollisionEnergyValid)
                {
                    activationCvParams.Add(
                        new CVParamType
                        {
                            accession = "MS:1000045",
                            name = "collision energy",
                            cvRef = "MS",
                            value = reaction.CollisionEnergy.ToString(),
                            unitCvRef = "UO",
                            unitAccession = "UO:0000266",
                            unitName = "electronvolt"
                        });
                }

                if (!OntologyMapping.DissociationTypes.TryGetValue(reaction.ActivationType, out var activation))
                {
                    activation = new CVParamType
                    {
                        accession = "MS:1000044",
                        name = "Activation Method",
                        cvRef = "MS",
                        value = ""
                    };
                }

                activationCvParams.Add(activation);
            }

            //increase reaction count after successful parsing
            reactionCount++;

            //Sometimes the property of supplemental activation is not set (Tune v4 on Tribrid),
            //or is On if *at least* one of the levels had SA (i.e. not necissirily the last one), thus we need to try (and posibly fail)
            try
            {
                reaction = scanEvent.GetReaction(reactionCount);

                if (reaction != null)
                {
                    if (reaction.CollisionEnergyValid)
                    {
                        activationCvParams.Add(
                            new CVParamType
                            {
                                accession = "MS:1002680",
                                name = "supplemental collision energy",
                                cvRef = "MS",
                                value = reaction.CollisionEnergy.ToString(),
                                unitCvRef = "UO",
                                unitAccession = "UO:0000266",
                                unitName = "electronvolt"
                            });
                    }

                    // Add the supplemental CV term
                    switch (reaction.ActivationType)
                    {
                        case ActivationType.HigherEnergyCollisionalDissociation:
                            activationCvParams.Add(new CVParamType
                            {
                                accession = "MS:1002678",
                                name = "supplemental beam-type collision-induced dissociation",
                                cvRef = "MS",
                                value = ""
                            }); break;

                        case ActivationType.CollisionInducedDissociation:
                            activationCvParams.Add(new CVParamType
                            {
                                accession = "MS:1002679",
                                name = "supplemental collision-induced dissociation",
                                cvRef = "MS",
                                value = ""
                            }); break;

                        default:
                            Log.Warn($"Unknown supplemental activation type: {reaction.ActivationType}");
                            ParseInput.NewWarn();
                            break;

                    }

                    //increase reaction count after successful parsing
                    reactionCount++;
                }
            }
            catch (IndexOutOfRangeException)
            {
                // If we failed do nothing
            }

            precursor.activation =
                new ParamGroupType
                {
                    cvParam = activationCvParams.ToArray()
                };

            precursors.Add(precursor);

            // The first SPS mass seems to be the same as the one from reaction or scan filter
            for (int n = 1; n < SPSMasses.Count; n++)
            {
                var SPSPrecursor = new PrecursorType
                {
                    selectedIonList =
                        new SelectedIonListType { count = "1", selectedIon = new ParamGroupType[1] },
                    spectrumRef = spectrumRef,
                    //Isolation window for SPS masses is the same as for the first precursor
                    isolationWindow =
                new ParamGroupType
                {
                    cvParam = new CVParamType[3]
                }
                };

                SPSPrecursor.isolationWindow.cvParam[0] =
                    new CVParamType
                    {
                        accession = "MS:1000827",
                        name = "isolation window target m/z",
                        value = SPSMasses[n].ToString(),
                        cvRef = "MS",
                        unitCvRef = "MS",
                        unitAccession = "MS:1000040",
                        unitName = "m/z"
                    };
                if (isolationWidth != null)
                {
                    var offset = isolationWidth.Value / 2 + reaction.IsolationWidthOffset;
                    SPSPrecursor.isolationWindow.cvParam[1] =
                        new CVParamType
                        {
                            accession = "MS:1000828",
                            name = "isolation window lower offset",
                            value = (isolationWidth.Value - offset).ToString(),
                            cvRef = "MS",
                            unitCvRef = "MS",
                            unitAccession = "MS:1000040",
                            unitName = "m/z"
                        };
                    SPSPrecursor.isolationWindow.cvParam[2] =
                        new CVParamType
                        {
                            accession = "MS:1000829",
                            name = "isolation window upper offset",
                            value = offset.ToString(),
                            cvRef = "MS",
                            unitCvRef = "MS",
                            unitAccession = "MS:1000040",
                            unitName = "m/z"
                        };
                }

                // Selected ion MZ only
                SPSPrecursor.selectedIonList.selectedIon[0] =
                    new ParamGroupType
                    {
                        cvParam = new CVParamType[]
                        {
                            new CVParamType
                            {
                                name = "selected ion m/z",
                                value = SPSMasses[n].ToString(),
                                accession = "MS:1000744",
                                cvRef = "MS",
                                unitCvRef = "MS",
                                unitAccession = "MS:1000040",
                                unitName = "m/z"
                            }
                        }
                    };

                // All SPS masses have the same activation (i.e. it was calculated above)
                SPSPrecursor.activation =
                    new ParamGroupType
                    {
                        cvParam = activationCvParams.ToArray()
                    };

                precursors.Add(SPSPrecursor);
            }

            //Add precursors from previous levels to the end of the list
            precursors.AddRange(prevPrecursors);

            return new PrecursorListType
            {
                count = precursors.Count.ToString(),
                precursor = precursors.ToArray()
            };

        }

        /// <summary>
        /// Populate the scan list element. Full version used for mass spectra,
        /// having Scan Event, scan Filter etc
        /// </summary>
        /// <param name="scanNumber">the scan number</param>
        /// <param name="scan">the scan object</param>
        /// <param name="scanFilter">the scan filter</param>
        /// <param name="scanEvent">the scan event</param>
        /// <param name="monoisotopicMass">the monoisotopic mass</param>
        /// <param name="ionInjectionTime">the ion injection time</param>
        /// <returns></returns>
        private ScanListType ConstructScanList(int scanNumber, ScanStatistics scanStat, IScanFilter scanFilter, IScanEvent scanEvent,
            double? monoisotopicMass, double? ionInjectionTime)
        {
            // Scan list
            var scanList = new ScanListType
            {
                count = "1",
                scan = new ScanType[1],
                cvParam = new CVParamType[1]
            };

            scanList.cvParam[0] = new CVParamType
            {
                accession = "MS:1000795",
                cvRef = "MS",
                name = "no combination",
                value = ""
            };

            // Reference the right instrument configuration
            if (!_massAnalyzers.TryGetValue(scanFilter.MassAnalyzer, out var instrumentConfigurationRef))
            {
                instrumentConfigurationRef = "IC1";
            }

            // Scan start time & scan filter string
            var scanTypeCvParams = new List<CVParamType>
            {
                new CVParamType
                {
                    name = "scan start time",
                    accession = "MS:1000016",
                    value = _rawFile.RetentionTimeFromScanNumber(scanNumber).ToString(),
                    unitCvRef = "UO",
                    unitAccession = "UO:0000031",
                    unitName = "minute",
                    cvRef = "MS"
                },
                new CVParamType
                {
                    name = "filter string", accession = "MS:1000512", value = scanEvent.ToString(), cvRef = "MS"
                }
            };

            // Ion injection time
            if (ionInjectionTime.HasValue)
            {
                scanTypeCvParams.Add(new CVParamType
                {
                    name = "ion injection time",
                    cvRef = "MS",
                    accession = "MS:1000927",
                    value = ionInjectionTime.Value.ToString(),
                    unitCvRef = "UO",
                    unitAccession = "UO:0000028",
                    unitName = "millisecond"
                });
            }

            var scanType = new ScanType
            {
                instrumentConfigurationRef = instrumentConfigurationRef,
                cvParam = scanTypeCvParams.ToArray()
            };

            // Monoisotopic mass
            if (monoisotopicMass.HasValue && monoisotopicMass.Value > ZeroDelta)
            {
                scanType.userParam = new UserParamType[1];
                scanType.userParam[0] = new UserParamType
                {
                    name = "[Thermo Trailer Extra]Monoisotopic M/Z:",
                    value = monoisotopicMass.Value.ToString(),
                    type = "xsd:float"
                };
            }

            // Scan window list
            scanType.scanWindowList = new ScanWindowListType
            {
                count = 1,
                scanWindow = new ParamGroupType[1]
            };
            var scanWindow = new ParamGroupType
            {
                cvParam = new CVParamType[2]
            };
            scanWindow.cvParam[0] = new CVParamType
            {
                name = "scan window lower limit",
                accession = "MS:1000501",
                value = scanStat.LowMass.ToString(),
                cvRef = "MS",
                unitAccession = "MS:1000040",
                unitCvRef = "MS",
                unitName = "m/z"
            };
            scanWindow.cvParam[1] = new CVParamType
            {
                name = "scan window upper limit",
                accession = "MS:1000500",
                value = scanStat.HighMass.ToString(),
                cvRef = "MS",
                unitAccession = "MS:1000040",
                unitCvRef = "MS",
                unitName = "m/z"
            };

            scanType.scanWindowList.scanWindow[0] = scanWindow;

            scanList.scan[0] = scanType;

            return scanList;
        }

        /// <summary>
        /// Populate the scan list element. Simple version used for PDA spectra,
        /// without Scan Event and other parameters
        /// </summary>
        /// <param name="scanNumber">the scan number</param>
        /// <param name="scan">the scan object</param>
        /// <returns></returns>
        private ScanListType ConstructScanList(int scanNumber, Scan scan)
        {
            // Scan list
            var scanList = new ScanListType
            {
                count = "1",
                scan = new ScanType[1],
                cvParam = new CVParamType[1]
            };

            scanList.cvParam[0] = new CVParamType
            {
                accession = "MS:1000795",
                cvRef = "MS",
                name = "no combination",
                value = ""
            };

            // Scan start time
            var scanTypeCvParams = new List<CVParamType>
            {
                new CVParamType
                {
                    name = "scan start time",
                    accession = "MS:1000016",
                    value = _rawFile.RetentionTimeFromScanNumber(scanNumber).ToString(),
                    unitCvRef = "UO",
                    unitAccession = "UO:0000031",
                    unitName = "minute",
                    cvRef = "MS"
                }
            };

            var scanType = new ScanType
            {
                cvParam = scanTypeCvParams.ToArray(),
                // Scan window list
                scanWindowList = new ScanWindowListType
                {
                    count = 1,
                    scanWindow = new ParamGroupType[1]
                }
            };
            var scanWindow = new ParamGroupType
            {
                cvParam = new CVParamType[2]
            };
            scanWindow.cvParam[0] = new CVParamType
            {
                name = "scan window lower limit",
                accession = "MS:1000501",
                value = scan.ScanStatistics.ShortWavelength.ToString(),
                cvRef = "MS",
                unitAccession = "UO:0000018",
                unitCvRef = "UO",
                unitName = "nanometer"
            };
            scanWindow.cvParam[1] = new CVParamType
            {
                name = "scan window upper limit",
                accession = "MS:1000500",
                value = scan.ScanStatistics.LongWavelength.ToString(),
                cvRef = "MS",
                unitAccession = "UO:0000018",
                unitCvRef = "UO",
                unitName = "nanometer"
            };

            scanType.scanWindowList.scanWindow[0] = scanWindow;

            scanList.scan[0] = scanType;

            return scanList;
        }

        /// <summary>
        /// Convert the double array into a byte array
        /// </summary>
        /// <param name="array">the double collection</param>
        /// <returns>the byte array</returns>
        private static byte[] Get64BitArray(ICollection<double> array)
        {
            Array bytes = Array.CreateInstance(typeof(byte), array.Count * sizeof(double));

            if (BitConverter.IsLittleEndian) //should be for most modern systems, but maybe..
            {
                Buffer.BlockCopy(array.ToArray(), 0, bytes, 0, bytes.Length); //copy the buffer directly
            }
            else //swap byte order of all elements in array
            {
                using (var memoryStream = new MemoryStream())
                {
                    foreach (var doubleValue in array)
                    {
                        var doubleValueByteArray = BitConverter.GetBytes(doubleValue);
                        Array.Reverse(doubleValueByteArray);
                        memoryStream.Write(doubleValueByteArray, 0, doubleValueByteArray.Length);
                    }

                    memoryStream.Position = 0;
                    bytes = memoryStream.ToArray();
                }
            }    

            return (byte[])bytes;
        }

        /// <summary>
        /// Convert the double array into a compressed zlib byte array
        /// </summary>
        /// <param name="array">the double collection</param>
        /// <returns>the byte array</returns>
        private static byte[] GetZLib64BitArray(ICollection<double> array)
        {
            // zero length array encoded by GZip produces non-zero length array; some downstream tools do not like it
            if (array.Count == 0) return new byte[0];

            byte[] bytes = Get64BitArray(array);

            using (var memoryStream = new MemoryStream())
            using (var outZStream = new ZOutputStream(memoryStream, zlibConst.Z_DEFAULT_COMPRESSION))
            {
                    outZStream.Write(bytes, 0, bytes.Length);
                
                outZStream.finish();
                memoryStream.Position = 0;
                bytes = memoryStream.ToArray();
            }

            return bytes;
        }

        /// <summary>
        /// Calculate the RAW file checksum
        /// </summary>
        /// <returns>the checksum string</returns>
        private string CalculateSHAChecksum()
        {
            using (var sha1 = SHA1.Create())
            {
                using (var stream = File.OpenRead(ParseInput.RawFilePath))
                {
                    var hash = sha1.ComputeHash(stream);
                    return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                }
            }
        }
    }
}