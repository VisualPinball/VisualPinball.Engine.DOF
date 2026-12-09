// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NUnit.Framework;
using VisualPinball.Engine.DOF.Configuration;

namespace VisualPinball.Engine.DOF.Test
{
	/// <summary>Imports into a store in a temporary folder, validated by the real native library.</summary>
	[TestFixture, NonParallelizable]
	public class DofImporterTests
	{
		private const string Header = "[version]\r\nversion=5467\r\n\r\n[Colors DOF]\r\nRed=#FF0000FF\r\n\r\n[Config DOF]\r\n";
		private static readonly string MainIni = Header + "#\"Rom\",\"Flipper Left\",\"Knocker\",\r\nafm,S1,S2\r\nt2,S3,0\r\n";
		private static readonly string SecondIni = Header + "afm,L5\r\n";

		private const string Cabinet = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>false</AutoConfigEnabled>"
			+ "<OutputControllers><PinControl><Name>PinControl 1</Name><Number>1</Number><ComPort>COM3</ComPort></PinControl>"
			+ "<TeensyStripController><Name>Teensy 1</Name><ComPortName>COM5</ComPortName></TeensyStripController>"
			+ "<ArtNet><Name>ArtNet 1</Name><Universe>1</Universe><BroadcastAddress>127.0.0.1</BroadcastAddress></ArtNet></OutputControllers>"
			+ "<Toys><LedWizEquivalent><Name>LedWizEquivalent 1</Name><LedWizNumber>1</LedWizNumber><Outputs /></LedWizEquivalent><RGBAToy><Name>Rgb</Name></RGBAToy></Toys></Cabinet>\r\n";

		// As DOF's installer writes it on Windows: absolute paths with backslashes, a log file, and a table folder.
		private const string WindowsGlobalConfig = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<GlobalConfig>"
			+ "<LedWizDefaultMinCommandIntervalMs>1</LedWizDefaultMinCommandIntervalMs>"
			+ "<IniFilesPath>C:\\DirectOutput\\Config</IniFilesPath>"
			+ "<CabinetConfigFilePattern>C:\\DirectOutput\\Config\\cabinet.xml</CabinetConfigFilePattern>"
			+ "<TableConfigFilePatterns><FilePattern>C:\\Visual Pinball\\Tables\\{TableName}.xml</FilePattern></TableConfigFilePatterns>"
			+ "<EnableLogging>true</EnableLogging><ClearLogOnSessionStart>true</ClearLogOnSessionStart>"
			+ "<LogFilePattern>C:\\DirectOutput\\DirectOutput.log</LogFilePattern></GlobalConfig>\r\n";

		private const string Mappings = "<?xml version=\"1.0\"?>\r\n<TableNameMappings><Mapping><TableName>Attack From Mars</TableName><RomName>afm</RomName></Mapping></TableNameMappings>\r\n";
		private const string Shapes = "<?xml version=\"1.0\"?>\r\n<ShapeDefinitions><BitmapFilePattern>DirectOutputShapes.png</BitmapFilePattern><Shapes /></ShapeDefinitions>\r\n";
		private const string TableXml = "<?xml version=\"1.0\"?>\r\n<Table><TableName>afm</TableName><AddLedControlConfig>true</AddLedControlConfig></Table>\r\n";

		private string _dir;
		private DofConfigStore _store;
		private DofImporter _importer;

		[SetUp]
		public void SetUp()
		{
			DofLibrary.EnsureCompatible();
			_dir = Path.Combine(Path.GetTempPath(), "vpe-dof-import", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_dir);
			_store = new DofConfigStore(Path.Combine(_dir, "store"));
			_importer = new DofImporter(_store);
		}

		[TearDown]
		public void TearDown()
		{
			try {
				Directory.Delete(_dir, true);
			} catch (IOException) {
			} catch (UnauthorizedAccessException) {
			}
		}

		private string Zip(string name, params (string entry, string content)[] entries)
		{
			var path = Path.Combine(_dir, name);
			using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) {
				foreach (var (entry, content) in entries) {
					using var writer = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
					writer.Write(content);
				}
			}
			return path;
		}

		private string Folder(string name, params (string file, string content)[] files)
		{
			var path = Path.Combine(_dir, name);
			foreach (var (file, content) in files) {
				var target = Path.Combine(path, file.Replace('/', Path.DirectorySeparatorChar));
				Directory.CreateDirectory(Path.GetDirectoryName(target));
				File.WriteAllText(target, content, new UTF8Encoding(false));
			}
			return path;
		}

		private static DofImportReport Accepted(DofImportReport report)
		{
			Assert.That(report.Accepted, Is.True, report.ToString());
			return report;
		}

		private static DofImportReport Rejected(DofImportReport report, string reason)
		{
			Assert.That(report.Accepted, Is.False, report.ToString());
			Assert.That(report.RejectionReason, Does.Contain(reason));
			return report;
		}

		private static bool Has(DofImportReport report, DofReportSeverity severity, string text) => report.Entries.Any(e => e.Severity == severity && e.Message.Contains(text));

		[Test]
		public void ImportsAConfigToolZip()
		{
			var report = Accepted(_importer.Import(Zip("config.zip",
				("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni), ("tablemappings.xml", Mappings),
				("DirectOutputShapes.xml", Shapes), ("DirectOutputShapes.png", "png"), ("readme.txt", "hello"))));
			var revision = _store.Active;
			Assert.That(revision.Id, Is.EqualTo(report.Revision));
			Assert.That(Has(report, DofReportSeverity.Info, "libdof reads 3 table rows for 2 devices"), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped readme.txt"), Is.True);
			Assert.That(revision.ReadReport(), Does.Contain("libdof reads"));
			Assert.That(revision.ReadOrigin(), Is.EqualTo("config.zip"));
			Assert.That(revision.CreatedUtc, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
			Assert.That(revision.CountWarnings(), Is.EqualTo(report.Entries.Count(e => e.Severity == DofReportSeverity.Warning)));

			var catalog = DofCatalog.Load(revision);
			Assert.That(catalog.Rows, Is.EqualTo(new[] { new DofRomRow(1, "afm"), new DofRomRow(1, "t2"), new DofRomRow(51, "afm") }));
			Assert.That(catalog.Devices[0].Ports, Is.EqualTo(new[] { "Flipper Left", "Knocker" }));
			Assert.That(catalog.TableMappings, Is.EqualTo(new[] { new KeyValuePair<string, string>("Attack From Mars", "afm") }));
			Assert.That(catalog.Match("afm_113b").Select(r => r.Device), Is.EqualTo(new[] { 1, 51 }));
			Assert.That(catalog.HasCabinet, Is.False);

			// Without a cabinet the generated global config leaves the cabinet empty, so DOF configures itself.
			var global = XDocument.Load(revision.GlobalConfigFile).Root;
			Assert.That(global.Element("IniFilesPath").Value, Is.EqualTo(revision.ConfigDir));
			Assert.That(global.Element("CabinetConfigFilePattern").Value, Is.Empty);
			Assert.That(global.Element("ShapeDefinitionFilePattern").Value, Is.EqualTo(Path.Combine(revision.ConfigDir, "DirectOutputShapes.xml")));
			Assert.That(File.Exists(Path.Combine(revision.ConfigDir, "DirectOutputShapes.png")), Is.True);
		}

		[Test]
		public void ImportsADownloadedZipAsAZipOfTheUser()
		{
			Accepted(_importer.Import(Folder("installed", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", Cabinet)), DofImportMode.Replace));
			var download = File.ReadAllBytes(Zip("download.zip", ("directoutputconfig.ini", Header + "afm,S7\r\n"), ("tablemappings.xml", Mappings)));
			var report = Accepted(_importer.ImportDownload(download, DofConfigToolClient.Origin, new Dictionary<string, string> { ["PinControl 1"] = "COM9" }));
			var revision = _store.Active;
			Assert.That(revision.ReadOrigin(), Is.EqualTo("the DOF Config Tool"));
			Assert.That(Has(report, DofReportSeverity.Info, "Downloaded from the DOF Config Tool."), Is.True, report.ToString());
			Assert.That(report.ToString(), Does.Not.Contain("Imported from"), "where it was kept for the import is no place of the user's");
			// merged: the cabinet stays, with the ports
			Assert.That(DofCatalog.Load(revision).Rows, Is.EqualTo(new[] { new DofRomRow(1, "afm") }));
			Assert.That(File.ReadAllText(Path.Combine(revision.ConfigDir, "Cabinet.xml")), Does.Contain("COM9"));
			Assert.That(Directory.GetFiles(Path.Combine(_dir, "store"), "*.zip", SearchOption.AllDirectories), Is.Empty, "the download isn't kept");

			Rejected(_importer.ImportDownload(Array.Empty<byte>(), DofConfigToolClient.Origin, null), "empty");
			Rejected(_importer.ImportDownload(Encoding.ASCII.GetBytes("PK not a zip"), DofConfigToolClient.Origin, null), "");
			// an ini the import doesn't take is none: the merge would keep the old ones and say it imported
			var noIni = File.ReadAllBytes(Zip("no-ini.zip", ("directoutputconfig-test.ini", MainIni), ("tablemappings.xml", Mappings)));
			Rejected(_importer.ImportDownload(noIni, DofConfigToolClient.Origin, null), "has no DOF ini file");
			// one that nobody waits for any more doesn't become active
			using (var cancellation = new System.Threading.CancellationTokenSource()) {
				cancellation.Cancel();
				Rejected(_importer.ImportDownload(download, DofConfigToolClient.Origin, null, cancellation.Token), "stopped");
			}
			Assert.That(_store.Active.Id, Is.EqualTo(revision.Id));
		}

		[Test]
		public void ConnectsABoardWhoseNameOnlyAToyNameStartsWith()
		{
			// "Left.Custom" is a toy's name, not an output of the board Left
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>true</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Name>Left</Name><Number>1</Number></LedWiz></OutputControllers>"
				+ "<Toys><Shaker><Name>Left.Custom</Name><OutputName>LedWiz 02.05</OutputName></Shaker></Toys></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("cabinet", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "The cabinet file names Left without connecting it to directoutputconfig.ini, so VPE connected them"), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).EquivalentDevices, Is.EqualTo(new[] { 1 }));
		}

		[Test]
		public void ConnectsTheBoardsTheCabinetNamesToTheirIniFiles()
		{
			// LedWiz 1 named without an equivalent; LedWiz 2 with a toy on one of its outputs; a PacDrive by its default name
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>true</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Name>Left</Name><Number>1</Number></LedWiz><LedWiz><Number>2</Number></LedWiz><PacDrive /></OutputControllers>"
				+ "<Toys><Shaker><Name>Shaker</Name><OutputName>LedWiz 02.05</OutputName></Shaker></Toys></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("cabinet", ("directoutputconfig.ini", MainIni), ("directoutputconfig2.ini", SecondIni),
				("directoutputconfig19.ini", SecondIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "The cabinet file names Left without connecting it to directoutputconfig.ini, so VPE connected them"), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Info, "The cabinet file names PacDrive without connecting it to directoutputconfig19.ini"), Is.True, report.ToString());
			Assert.That(report.ToString(), Does.Not.Contain("names LedWiz 02"), "a toy of the cabinet file uses it already");
			var revision = _store.Active;
			Assert.That(DofCatalog.Load(revision).EquivalentDevices, Is.EqualTo(new[] { 1, 19 }));
			var toys = XDocument.Load(Path.Combine(revision.ConfigDir, "Cabinet.xml")).Root.Element("Toys").Elements("LedWizEquivalent").ToList();
			Assert.That(toys.Select(t => t.Element("Name").Value), Is.EqualTo(new[] { "Left Equivalent", "PacDrive Equivalent" }));
			var outputs = toys[0].Element("Outputs").Elements().ToList();
			Assert.That(outputs.Count, Is.EqualTo(32));
			Assert.That((outputs[4].Element("OutputName").Value, outputs[4].Element("LedWizEquivalentOutputNumber").Value), Is.EqualTo(("Left\\Left.05", "5")), "as DOF names a LedWiz's outputs");
			Assert.That(toys[1].Element("Outputs").Elements().Select(o => o.Element("OutputName").Value).Last(), Is.EqualTo("PacDrive.16"), "as DOF names a PacDrive's");

			// imported again, nothing more is added
			var again = Accepted(_importer.Import(Zip("again.zip", ("directoutputconfig.ini", MainIni))));
			Assert.That(again.ToString(), Does.Not.Contain("VPE connected"));
			Assert.That(XDocument.Load(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")).Root.Element("Toys").Elements("LedWizEquivalent").Count(), Is.EqualTo(2));
		}

		[Test]
		public void LeavesTheCabinetAndGlobalConfigOutOfADownload()
		{
			Accepted(_importer.Import(Folder("installed", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", Cabinet)), DofImportMode.Replace));
			var download = File.ReadAllBytes(Zip("download.zip", ("directoutputconfig.ini", Header + "afm,S7\r\n"),
				("Cabinet.xml", Cabinet.Replace("<Name>Test</Name>", "<Name>Downloaded</Name>")), ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig)));
			var report = Accepted(_importer.ImportDownload(download, DofConfigToolClient.Origin, null));
			Assert.That(Has(report, DofReportSeverity.Warning, "Left out of the download from the DOF Config Tool: Cabinet.xml, GlobalConfig_B2SServer.xml."), Is.True, report.ToString());
			var revision = _store.Active;
			Assert.That(DofCatalog.Load(revision).Rows, Is.EqualTo(new[] { new DofRomRow(1, "afm") }), "the ini files are the download's");
			Assert.That(File.ReadAllText(Path.Combine(revision.ConfigDir, "Cabinet.xml")), Does.Contain("<Name>Test</Name>"), "the cabinet stays the user's");
			Assert.That(File.Exists(Path.Combine(revision.BasePath, DofRevision.SourceFolder, "GlobalConfig_B2SServer.xml")), Is.False);
		}

		[Test]
		public void SaysWhichDevicesAMergeNoLongerConfigures()
		{
			Accepted(_importer.Import(Zip("before.zip", ("directoutputconfig30.ini", MainIni), ("directoutputconfig51.ini", SecondIni), ("directoutputconfig52.ini", SecondIni))));
			var report = Accepted(_importer.Import(Zip("after.zip", ("directoutputconfig30.ini", MainIni))));
			Assert.That(Has(report, DofReportSeverity.Warning, "Once imported, devices 51, 52 are no longer configured"), Is.True, report.ToString());
			report = Accepted(_importer.Import(Zip("again.zip", ("directoutputconfig30.ini", MainIni))));
			Assert.That(Has(report, DofReportSeverity.Warning, "no longer configured"), Is.False, report.ToString());
		}

		[Test]
		public void CatalogKnowsTheOutputsTheCabinetMaps()
		{
			var outputs = string.Concat(new[] { 1, 4, 2, 2000000000 }.Select(n => $"<LedWizEquivalentOutput><OutputName>Out {n}</OutputName><LedWizEquivalentOutputNumber>{n}</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"));
			var cabinet = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Cabinet><Name>Test</Name><OutputControllers /><Toys>"
				+ $"<LedWizEquivalent><Name>LedWizEquivalent 30</Name><LedWizNumber>30</LedWizNumber><Outputs>{outputs}</Outputs></LedWizEquivalent>"
				+ "<LedWizEquivalent><Name>Broken</Name><LedWizNumber>x</LedWizNumber><Outputs>" + outputs + "</Outputs></LedWizEquivalent>"
				+ "</Toys></Cabinet>\r\n";
			Accepted(_importer.Import(Folder("Mapped", ("Config/cabinet.xml", cabinet), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0\r\n"))));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.CabinetOutputs, Is.EqualTo(new Dictionary<int, int> { [30] = 4 }), "the highest output a controller can have, by the device it stands for");
			Assert.That(catalog.Devices.Single().PortCount, Is.EqualTo(1), "the ini itself puts nothing past the knocker");
		}

		[Test]
		public void AStripOfTheCabinetTakesThreeOutputs()
		{
			var cabinet = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Cabinet><Name>Test</Name><OutputControllers /><Toys>"
				+ "<LedStrip><Name>Undercab</Name><Width>1</Width><Height>60</Height></LedStrip>"
				+ "<LedWizEquivalent><Name>LedWizEquivalent 30</Name><LedWizNumber>30</LedWizNumber><Outputs>"
				+ "<LedWizEquivalentOutput><OutputName>Undercab</OutputName><LedWizEquivalentOutputNumber>4</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"
				+ "</Outputs></LedWizEquivalent></Toys></Cabinet>\r\n";
			// nothing lights the strip yet: the ini alone can't tell it from three single outputs
			Accepted(_importer.Import(Folder("Strip", ("Config/cabinet.xml", cabinet), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			var catalog = DofCatalog.Load(_store.Active);
			var device = catalog.Devices.Single();
			Assert.That(device.RgbPorts, Is.EqualTo(new[] { 4 }));
			// named as the cabinet names it, all three outputs on the board, so it can be given triggers
			Assert.That(device.Ports[3], Is.EqualTo("Undercab"));
			Assert.That(device.PortCount, Is.EqualTo(6));
		}

		[Test]
		public void AStripDoesNotTakeOutputsTheConfigurationUses()
		{
			var cabinet = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Cabinet><Name>Test</Name><OutputControllers /><Toys>"
				+ "<LedStrip><Name>Undercab</Name><Width>1</Width><Height>60</Height></LedStrip>"
				+ "<LedWizEquivalent><Name>LedWizEquivalent 30</Name><LedWizNumber>30</LedWizNumber><Outputs>"
				+ "<LedWizEquivalentOutput><OutputName>Undercab</OutputName><LedWizEquivalentOutputNumber>4</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"
				+ "</Outputs></LedWizEquivalent></Toys></Cabinet>\r\n";
			// a solenoid on port 5, where the strip's green would be: the strip stays one output and the solenoid keeps its own
			Accepted(_importer.Import(Folder("Strip", ("Config/cabinet.xml", cabinet), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,S12,0\r\n"))));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.Devices.Single().RgbPorts, Is.Empty);
		}

		[Test]
		public void RelocatesAWindowsAuthoredConfiguration()
		{
			_importer.WindowsPortNames = false;
			var report = Accepted(_importer.Import(Folder("DirectOutput",
				("Config/GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("Config/cabinet.xml", Cabinet), ("Config/directoutputconfig.ini", MainIni))));
			var revision = _store.Active;
			var global = XDocument.Load(revision.GlobalConfigFile).Root;
			Assert.That(global.Element("IniFilesPath").Value, Is.EqualTo(revision.ConfigDir));
			Assert.That(global.Element("CabinetConfigFilePattern").Value, Is.EqualTo(Path.Combine(revision.ConfigDir, "cabinet.xml")));
			Assert.That(global.Element("TableConfigFilePatterns").Elements(), Is.Empty, "no table config is loaded");
			Assert.That(global.Element("LogFilePattern").Value, Is.Empty);
			Assert.That(global.Element("ClearLogOnSessionStart").Value, Is.EqualTo("false"));
			Assert.That(global.Element("LedWizDefaultMinCommandIntervalMs").Value, Is.EqualTo("1"), "other settings are kept");
			Assert.That(File.ReadAllText(Path.Combine(revision.BasePath, "source", DofGlobalConfig.FileName)), Does.Contain("C:\\DirectOutput"), "the original is kept for merges");

			Assert.That(Has(report, DofReportSeverity.Warning, "COM3, a Windows port name"), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Warning, "RGBAToy"), Is.True, "toys libdof skips are named");
			Assert.That(report.Entries.Any(e => e.Topic == DofReportTopic.Relocation && e.Message.Contains("cabinet.xml of this configuration")), Is.True);
			// Each controller's own element: ComPort for PinControl (and PinOne), ComPortName for the strip controllers.
			Assert.That(DofCatalog.Load(revision).SerialPorts, Is.EqualTo(new[] { "COM3", "COM5" }));
			Assert.That(revision.ReadSerialPorts(), Is.EqualTo(new[] { "COM3", "COM5" }));
			Assert.That(revision.ReadOrigin(), Is.EqualTo("the folder DirectOutput"));
			Assert.That(revision.CountWarnings(), Is.EqualTo(report.Entries.Count(e => e.Severity == DofReportSeverity.Warning)).And.GreaterThan(0));
			Assert.That(DofCatalog.Load(revision).HasCabinet, Is.True);
			Assert.That(DofCatalog.Load(revision).CabinetOutputs, Is.Empty, "a LedWiz equivalent without outputs maps none");

			// The serial port gets this computer's name in a new revision; the import itself is unchanged.
			var overridden = Accepted(_importer.ApplySerialOverrides(new Dictionary<string, string> { ["PinControl 1"] = "/dev/ttyACM0", ["Teensy 1"] = "/dev/ttyACM1" }));
			Assert.That(overridden.Revision, Is.Not.EqualTo(revision.Id));
			Assert.That(DofCatalog.Load(_store.Active).SerialPorts, Is.EqualTo(new[] { "/dev/ttyACM0", "/dev/ttyACM1" }));
			Assert.That(XDocument.Load(Path.Combine(_store.Active.ConfigDir, "cabinet.xml")).Root.Descendants("PinControl").Single().Element("ComPort").Value, Is.EqualTo("/dev/ttyACM0"));
			Rejected(_importer.ApplySerialOverrides(new Dictionary<string, string> { ["ArtNet 1"] = "/dev/ttyACM1" }), "has no serial port");
			Rejected(_importer.ApplySerialOverrides(new Dictionary<string, string> { ["Nope"] = "/dev/ttyACM1" }), "no controller named");
		}

		[Test]
		public void SerialPortsGoIntoTheImportItself()
		{
			Accepted(_importer.Import(Zip("before.zip", ("directoutputconfig.ini", MainIni))));
			var before = _store.Active;

			var report = Accepted(_importer.Import(Folder("ported",
				("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("cabinet.xml", Cabinet), ("directoutputconfig.ini", MainIni)),
				DofImportMode.Replace, new Dictionary<string, string> { ["PinControl 1"] = "/dev/ttyACM0", ["Nope"] = "/dev/ttyACM1" }));
			Assert.That(XDocument.Load(Path.Combine(_store.Active.ConfigDir, "cabinet.xml")).Root.Descendants("PinControl").Single().Element("ComPort").Value, Is.EqualTo("/dev/ttyACM0"));
			Assert.That(Has(report, DofReportSeverity.Warning, "no controller named \"Nope\""), Is.True, report.ToString());
			Assert.That(Directory.GetDirectories(_store.RevisionsDir), Is.EquivalentTo(new[] { Path.Combine(_store.RevisionsDir, _store.Active.Id) }), "one revision for the import and its ports");
			Assert.That(Directory.Exists(before.BasePath), Is.False, "the configuration it replaced is gone");
		}

		[Test]
		public void ReadsACabinetWithADefaultNamespaceAsLibdofDoes()
		{
			// tinyxml2 matches element names as written, so libdof reads this cabinet as one without the namespace.
			var cabinet = Cabinet.Replace("<Cabinet>", "<Cabinet xmlns=\"http://example.org/dof\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">");
			Accepted(_importer.Import(Folder("namespaced",
				("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("cabinet.xml", cabinet), ("directoutputconfig.ini", MainIni))));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.Controllers.Select(c => c.Type), Is.EqualTo(new[] { "PinControl", "TeensyStripController", "ArtNet" }));
			Assert.That(catalog.Controllers.Select(c => c.Name), Is.EqualTo(new[] { "PinControl 1", "Teensy 1", "ArtNet 1" }));
			Assert.That(catalog.SerialPorts, Is.EqualTo(new[] { "COM3", "COM5" }));
			Assert.That(_store.Active.ReadSerialPorts(), Is.EqualTo(new[] { "COM3", "COM5" }));

			// A port for this computer replaces the element libdof reads instead of adding one it would not.
			Accepted(_importer.ApplySerialOverrides(new Dictionary<string, string> { ["Teensy 1"] = "/dev/ttyACM1" }));
			Assert.That(DofCatalog.Load(_store.Active).SerialPorts, Is.EqualTo(new[] { "COM3", "/dev/ttyACM1" }));
			var teensy = XDocument.Load(Path.Combine(_store.Active.ConfigDir, "cabinet.xml")).Root.Descendants().Single(e => e.Name.LocalName == "TeensyStripController");
			Assert.That(teensy.Elements().Count(e => e.Name.LocalName == "ComPortName"), Is.EqualTo(1));
		}

		[Test]
		public void APrefixedCabinetRootIsNoCabinet()
		{
			var revision = new DofRevision("prefixed", Path.Combine(_dir, "prefixed"));
			Directory.CreateDirectory(revision.ConfigDir);
			var cabinet = Path.Combine(revision.ConfigDir, "Cabinet.xml");
			// libdof matches the root as written: a default namespace still makes a cabinet, a prefix does not
			File.WriteAllText(cabinet, "<?xml version=\"1.0\"?><Cabinet xmlns=\"http://example.org/dof\"><AutoConfigEnabled>false</AutoConfigEnabled></Cabinet>");
			Assert.That(DofCatalog.Load(revision).HasCabinet, Is.True);
			File.WriteAllText(cabinet, "<?xml version=\"1.0\"?><d:Cabinet xmlns:d=\"http://example.org/dof\"><d:AutoConfigEnabled>false</d:AutoConfigEnabled></d:Cabinet>");
			Assert.That(DofCatalog.Load(revision).HasCabinet, Is.False);
		}

		[Test]
		public void ReadsElementsAsTinyxml2Does()
		{
			var root = XDocument.Parse("<Cabinet xmlns=\"http://example.org/dof\" xmlns:p=\"http://example.org/p\">"
				+ "<A><!-- off -->false</A><B><C /></B><C>text</C><p:D>prefixed</p:D><E><!-- a --><!-- b --> x </E><F /></Cabinet>").Root;
			Assert.That(DofXml.LiteralName(root), Is.EqualTo("Cabinet"), "a default namespace does not change the name");
			Assert.That(DofXml.FirstChild(root, "D"), Is.Null, "a prefix does");
			Assert.That(DofXml.Text(DofXml.FirstChild(root, "p:D")), Is.EqualTo("prefixed"));
			Assert.That(DofXml.Text(DofXml.FirstChild(root, "A")), Is.EqualTo("false"), "comments before the text are skipped");
			Assert.That(DofXml.Text(DofXml.FirstChild(root, "E")), Is.EqualTo(" x "), "the text is as written");
			Assert.That(DofXml.Text(DofXml.FirstChild(root, "B")), Is.Null, "an element first is no text");
			Assert.That(DofXml.Text(DofXml.FirstChild(root, "C")), Is.EqualTo("text"), "only children count, not deeper elements");
			Assert.That(DofXml.Text(DofXml.FirstChild(root, "F")), Is.Null);
		}

		[Test]
		public void NamesControllersAsLibdofDoes()
		{
			// Each type's FromXml: pac boards take only the attribute (libdof writes them so), a LedWiz only the element,
			// the others the attribute before the element. Without a name libdof names the controller itself.
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<PacDrive Name=\"Main\" />"
				+ "<LedWiz Name=\"ignored\"><Name>LW</Name><Number>1</Number></LedWiz>"
				+ "<TeensyStripController Name=\"Strip\"><Name>Other</Name><ComPortName>COM5</ComPortName></TeensyStripController>"
				+ "<PinControl Name=\"\"><Name>ignored</Name><Number>1</Number><ComPort>COM3</ComPort></PinControl>"
				+ "<PacUIO Id=\"1\"><Name>ignored</Name></PacUIO>"
				+ "</OutputControllers></Cabinet>\r\n";
			Accepted(_importer.Import(Folder("named",
				("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("cabinet.xml", cabinet), ("directoutputconfig.ini", MainIni))));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.Controllers.Select(c => (c.Type, c.Name, c.Named)), Is.EqualTo(new[] {
				("PacDrive", "Main", true),
				("LedWiz", "LW", true),
				("TeensyStripController", "Strip", true),
				("PinControl", "PinControl", false),
				("PacUIO", "PacUIO", false),
			}));
			Assert.That(catalog.Controllers.Select(c => c.Number), Is.EqualTo(new[] { 0, 1, 0, 1, 1 }), "a LedWiz's Number element, a Pac board's Id attribute");

			// A port for a controller named by its attribute reaches it.
			Accepted(_importer.ApplySerialOverrides(new Dictionary<string, string> { ["Strip"] = "/dev/ttyACM1", ["PinControl"] = "/dev/ttyACM0" }));
			Assert.That(DofCatalog.Load(_store.Active).SerialPorts, Is.EquivalentTo(new[] { "/dev/ttyACM1", "/dev/ttyACM0" }));
		}

		[Test]
		public void MergeKeepsTheCabinetAndReplacesAllIniFiles()
		{
			Accepted(_importer.Import(Folder("first",
				("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("cabinet.xml", Cabinet), ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni),
				("afm.xml", TableXml))));
			var report = Accepted(_importer.Import(Zip("update.zip", ("directoutputconfig.ini", Header + "afm,S7\r\nnewrom,S1\r\n"))));
			Assert.That(Has(report, DofReportSeverity.Info, "Kept from the previous configuration"), Is.True);

			var revision = _store.Active;
			var catalog = DofCatalog.Load(revision);
			Assert.That(catalog.Rows, Is.EqualTo(new[] { new DofRomRow(1, "afm"), new DofRomRow(1, "newrom") }), "device 51 is gone with the old ini set");
			Assert.That(catalog.Controllers.Select(c => c.Name), Is.EqualTo(new[] { "PinControl 1", "Teensy 1", "ArtNet 1" }));
			Assert.That(catalog.TableConfigs, Is.EqualTo(new[] { "afm" }));
			Assert.That(XDocument.Load(revision.GlobalConfigFile).Root.Element("LedWizDefaultMinCommandIntervalMs"), Is.Not.Null, "the imported global config is kept");

			Accepted(_importer.Import(Zip("replace.zip", ("directoutputconfig.ini", MainIni)), DofImportMode.Replace));
			Assert.That(DofCatalog.Load(_store.Active).Controllers, Is.Empty, "replace drops the cabinet");
			Assert.That(_store.Active.TableConfigs, Is.Empty);
		}

		[Test]
		public void RgbToysTakeThreePortsAsLibdofCountsThem()
		{
			// Ports 1-2 single, 3 unassigned, 4-6 an RGB flasher whose name is on its first port, 7 single, and an RGB toy on
			// 8-10 that the header ends before naming its other ports. One row writes the flasher as a colour (one column),
			// another as three plain columns, a third through a variable. "shifted" has a colour in the slingshot's column:
			// that shifts its own columns, not the cabinet's ports.
			var head = "[version]\r\nversion=5467\r\n\r\n[Colors DOF]\r\nRed=#FF0000FF\r\nYellow=#FFFF00FF\r\n\r\n[Variables DOF]\r\nflash=E110 Yellow\r\n\r\n[Config DOF]\r\n";
			var ini = head
				+ "#\"Rom\",\"Slingshot\",\"Coin\",\"\",\"Flasher\",\"\",\"\",\"Knocker\",\"Beacon\",\r\n"
				+ "colour,E1,E2,0,E3 Red w400/E4 #00FF00,S5,E9 #ff00ff00 f200\r\n"
				+ "plain,E1,E2,0,0,0,0,S5\r\n"
				+ "variable,E1,0,0,@flash@,0\r\n"
				+ "shifted,S11 Red 50 AH100,E2,0,0,0,0,0\r\n";
			Accepted(_importer.Import(Zip("config.zip", ("directoutputconfig.ini", ini))));
			var device = DofCatalog.Load(_store.Active).Devices.Single();
			Assert.That(device.RgbPorts, Is.EqualTo(new[] { 4, 8 }));
			Assert.That(device.PortCount, Is.EqualTo(10), "the beacon's blue port, past the header's 8");

			// Without a header, every row's colours count, and the ports as far as a row reaches.
			Accepted(_importer.Import(Zip("plain.zip", ("directoutputconfig.ini", head + "colour,E1,E2,0,E3 Red,S5\r\n"))));
			device = DofCatalog.Load(_store.Active).Devices.Single();
			Assert.That(device.RgbPorts, Is.EqualTo(new[] { 4 }));
			Assert.That(device.PortCount, Is.EqualTo(7));
		}

		[Test]
		public void RgbPortsFollowHowLibdofReadsTheRows()
		{
			Ports("rom,(max(S1,S2)>0) Red,E3", new[] { 1 }, 4, "the comma of a condition does not end its column");
			Ports("[Variables DOF]\r\n@flash@=E1 Red\r\n[Config DOF]\r\nrom,@flash@,S2", new[] { 1 }, 4, "a variable defined with its @s");
			Ports("[TableVariables]\r\nrom,flash=E1 Red/dim={S1 I24/S2}\r\n[Config DOF]\r\nrom,@flash@,@dim@,S3\r\nother,@flash@", new[] { 1 }, 5, "a ROM's own variables");
			Ports("[Colors DOF]\r\nWhite=#FFFFFFFF\r\n[Config DOF]\r\nrom,S1 Orange,S2 White", new[] { 1, 4 }, 6, "any word is a colour to libdof");
			Ports("rom,OFF White,S2", new int[0], 2, "a setting fixed off is dropped");
			Ports("rom,S1 Red 1 2 3,S2 APCRED", new int[0], 2, "a setting libdof cannot parse is dropped, and a plasma's second colour is not the toy's");
			Ports("#\"Rom\",\"Knocker\"\r\nrom,S1,S2", new int[0], 2, "a row reaching past the header");
			Ports("#\"Rom\",\"Knocker\"\r\nrom,S1,S2 Red,S3", new[] { 2 }, 5, "an RGB toy past the header");
			Ports("[Variables DOF]\r\nflashcolour=S1 Red\r\nflash=@flashcolour@\r\n[Config DOF]\r\nrom,@flash@,S2", new[] { 1 }, 4, "a variable that uses another");
			Ports("[Config outs]\r\nold,S1 Red,S2\r\n[Config DOF]\r\nrom,S1,S2", new int[0], 2, "only the [Config DOF] section where there is one");
			Ports("rom,S1,S2\r\nROM,S1 Red,S2", new int[0], 2, "the first row of a ROM");
			Ports("#\"Rom\",\"Knocker\"\r\nrom,S1,0,OFF,0", new int[0], 1, "past the header, columns of 0 put nothing on the board");
			Ports("rom,S1,0,OFF,0", new int[0], 4, "without a header, the columns a row writes are the board's ports");
			Ports("#\"Rom\",\"Knocker\",\"\"\r\nrom,S1,0", new int[0], 2, "a quoted empty name at the header's end is a port");
			Ports("[Config DOF]\r\n#\"Rom\",\"Flasher\",\"\",\"\"\r\nrom,S1 Red\r\n[Config outs]\r\n#\"Rom\",\"A\",\"B\",\"C\"\r\nold,S1", new[] { 1 }, 3,
				"the header of the section the rows come from");
			var timer = System.Diagnostics.Stopwatch.StartNew();
			Ports("[Variables DOF]\r\na=" + string.Concat(Enumerable.Repeat("@a@", 100)) + "\r\n[Config DOF]\r\nrom,@a@,S2", new int[0], 2,
				"a variable that uses itself stops growing the row");
			Assert.That(timer.ElapsedMilliseconds, Is.LessThan(2000));
		}

		private void Ports(string config, int[] rgb, int extent, string because)
		{
			var path = Path.Combine(_dir, "directoutputconfig30.ini");
			File.WriteAllText(path, config.Contains("[Config DOF]") ? config : "[Config DOF]\r\n" + config);
			var ini = DofIniFile.Load(path);
			Assert.That(ini.RgbPorts, Is.EqualTo(rgb), because);
			Assert.That(ini.PortExtent, Is.EqualTo(extent), because);
		}

		[Test]
		public void TheConfigToolsCabinetExportIsNamedAsSuch()
		{
			var export = Path.Combine(_dir, "My Cabinet.json");
			File.WriteAllText(export, "{\"type\":\"cabinet\",\"name\":\"My Cabinet\",\"variables\":{\"pwm\":true},\"devices\":[{\"name\":\"Ledwiz 1\",\"outputs\":32}]}");
			Rejected(_importer.Import(export), "download its zip");
			var other = Path.Combine(_dir, "other.json");
			File.WriteAllText(other, "{\"type\":\"table\"}");
			Rejected(_importer.Import(other), "not a DOF configuration file");
			File.WriteAllText(other, "{\"type\":\"table\",\"settings\":{\"type\":\"cabinet\"}}");
			Rejected(_importer.Import(other), "not a DOF configuration file");
		}

		[Test]
		public void RejectedImportKeepsTheActiveConfiguration()
		{
			Accepted(_importer.Import(Zip("good.zip", ("directoutputconfig.ini", MainIni))));
			var active = _store.Active.Id;
			Rejected(_importer.Import(Zip("bad.zip", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", "<Cabinet><Name>"))), "not valid XML");
			Assert.That(_store.Active.Id, Is.EqualTo(active));
			Assert.That(Directory.GetDirectories(Path.Combine(_store.Root, "revisions")), NUnit.Framework.Has.Length.EqualTo(1), "nothing is left of the rejected import");
			Assert.That(Directory.Exists(Path.Combine(_store.Root, "staging")) ? Directory.GetDirectories(Path.Combine(_store.Root, "staging")) : new string[0], Is.Empty);
		}

		[TestCase("../directoutputconfig.ini")]
		[TestCase("/directoutputconfig.ini")]
		[TestCase("C:/directoutputconfig.ini")]
		[TestCase("a/./directoutputconfig.ini")]
		public void RejectsZipEntriesThatLeaveTheFolder(string entry)
		{
			Rejected(_importer.Import(Zip("hostile.zip", ("directoutputconfig51.ini", MainIni), (entry, MainIni))), "leaves the zip's folder");
			Assert.That(_store.Active, Is.Null);
		}

		[Test]
		public void BoundsSizesAndCounts()
		{
			_importer.Limits.MaxFileBytes = 1000;
			Rejected(_importer.Import(Zip("big.zip", ("directoutputconfig.ini", MainIni + new string('#', 2000)))), "more than the 1000");
			_importer.Limits.MaxFileBytes = 64L * 1024 * 1024;

			_importer.Limits.MaxEntries = 2;
			Rejected(_importer.Import(Zip("many.zip", ("directoutputconfig.ini", MainIni), ("a.xml", Mappings), ("b.xml", Mappings))), "entries");
			_importer.Limits.MaxEntries = 5000;

			_importer.Limits.MaxDepth = 2;
			Rejected(_importer.Import(Zip("deep.zip", ("directoutputconfig.ini", MainIni), ("a/b/c/tablemappings.xml", Mappings))), "nested deeper");
			_importer.Limits.MaxTotalBytes = 150;
			_importer.Limits.MaxDepth = 8;
			Rejected(_importer.Import(Zip("total.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", MainIni))), "unpacks to more");
			Assert.That(_store.Active, Is.Null);
		}

		[Test]
		public void RejectsXmlWithADocumentType()
		{
			var entity = "<?xml version=\"1.0\"?>\r\n<!DOCTYPE Cabinet [<!ENTITY e SYSTEM \"file:///etc/passwd\">]>\r\n<Cabinet><Name>&e;</Name></Cabinet>\r\n";
			Rejected(_importer.Import(Zip("dtd.zip", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", entity))), "Cabinet.xml");
		}

		[Test]
		public void RejectsTwoDifferentFilesWithOneName()
		{
			Rejected(_importer.Import(Zip("two.zip", ("a/directoutputconfig.ini", MainIni), ("b/directoutputconfig.ini", SecondIni))), "two different files named");
			// The same file twice is fine.
			Accepted(_importer.Import(Zip("same.zip", ("a/directoutputconfig.ini", MainIni), ("b/directoutputconfig.ini", MainIni))));
		}

		[Test]
		public void SkipsExamplesAndOtherConfigurations()
		{
			// DOF's config folder often has an Examples folder in it, with files of the same names.
			var report = Accepted(_importer.Import(Folder("Config",
				("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("cabinet.xml", Cabinet), ("directoutputconfig.ini", MainIni),
				("Examples/GlobalConfig_B2SServer.xml", "<GlobalConfig />"), ("Examples/cabinet.xml", "<Cabinet><Name>"), ("Examples/more/directoutputconfig51.ini", SecondIni)),
				DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped the folder Examples: it holds DOF's examples."), Is.True, report.ToString());
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.Devices.Select(d => d.Number), Is.EqualTo(new[] { 1 }));
			Assert.That(catalog.Controllers.Select(c => c.Name), Is.EqualTo(new[] { "PinControl 1", "Teensy 1", "ArtNet 1" }));

			// In a folder around it, the shallowest folder with an ini file is the configuration, or the one named Config.
			// Other folders with ini files are other configurations; files elsewhere, such as a cabinet, still count.
			report = Accepted(_importer.Import(Folder("DirectOutput",
				("Config/directoutputconfig51.ini", MainIni), ("Config/Old/directoutputconfig51.ini", SecondIni),
				("Backup/directoutputconfig51.ini", SecondIni), ("Backup/cabinet.xml", "<Cabinet><Name>"), ("Hardware/cabinet.xml", Cabinet)),
				DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped the folder Backup (2 files): it is not the configuration folder, which is Config."), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped the folder Config/Old (1 file)"), Is.True, report.ToString());
			Assert.That(File.ReadAllText(Path.Combine(_store.Active.ConfigDir, "directoutputconfig51.ini")), Is.EqualTo(MainIni));
			Assert.That(DofCatalog.Load(_store.Active).HasCabinet, Is.True);

			// The configuration folder's own file wins over one of the same name elsewhere.
			report = Accepted(_importer.Import(Folder("own",
				("directoutputconfig.ini", MainIni), ("cabinet.xml", Cabinet), ("Saved/cabinet.xml", "<Cabinet><Name>Saved</Name></Cabinet>")),
				DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped Saved/cabinet.xml: the configuration folder has its own cabinet.xml."), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).Controllers, NUnit.Framework.Has.Count.EqualTo(3));

			// A directoutputconfig ini deeper down is the configuration, not a ledcontrol one above it.
			report = Accepted(_importer.Import(Folder("legacy",
				("ledcontrol.ini", "[Colors LedWiz]\r\nRed=48,0,0\r\n\r\n[Config outs]\r\nafm,S1\r\n"), ("Config/directoutputconfig30.ini", MainIni)),
				DofImportMode.Replace));
			Assert.That(DofCatalog.Load(_store.Active).Devices.Select(d => d.Number), Is.EqualTo(new[] { 30 }), report.ToString());

			// An example is never the configuration, even a current one next to a ledcontrol configuration.
			report = Accepted(_importer.Import(Folder("examples",
				("ledcontrol.ini", "[Colors LedWiz]\r\nRed=48,0,0\r\n\r\n[Config outs]\r\nafm,S1\r\n"), ("Examples/directoutputconfig51.ini", MainIni)),
				DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped the folder Examples: it holds DOF's examples."), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).Devices.Select(d => d.Number), Is.EqualTo(new[] { 1 }), report.ToString());

			// Nor are examples read when only they have ini files: a cabinet merged in keeps the ini files it had.
			report = Accepted(_importer.Import(Folder("cabinet only", ("cabinet.xml", Cabinet), ("Examples/directoutputconfig51.ini", MainIni))));
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped the folder Examples: it holds DOF's examples."), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).Devices.Select(d => d.Number), Is.EqualTo(new[] { 1 }), report.ToString());

			// Examples are skipped before the limits: an oversized one doesn't stop the configuration, in a folder or a zip.
			_importer.Limits.MaxFileBytes = 1000;
			try {
				var big = new string('x', 2000);
				report = Accepted(_importer.Import(Folder("big examples", ("directoutputconfig.ini", MainIni), ("Examples/Sub/cabinet.xml", big)), DofImportMode.Replace));
				Assert.That(Has(report, DofReportSeverity.Info, "Skipped the folder Examples: it holds DOF's examples."), Is.True, report.ToString());
				report = Accepted(_importer.Import(Zip("big examples.zip", ("Config/directoutputconfig.ini", MainIni), ("Config/examples/cabinet.xml", big))));
				Assert.That(Has(report, DofReportSeverity.Info, "Skipped the folder Config/examples: it holds DOF's examples."), Is.True, report.ToString());
				// nor do a zip's examples count as entries, or against the depth
				_importer.Limits.MaxEntries = 2;
				_importer.Limits.MaxDepth = 2;
				Accepted(_importer.Import(Zip("many examples.zip", ("directoutputconfig.ini", MainIni),
					("Examples/a.xml", Mappings), ("Examples/b.xml", Mappings), ("Examples/c/d/e/f.xml", Mappings))));
				// nor does a folder's examples folder itself
				_importer.Limits.MaxEntries = 1;
				Accepted(_importer.Import(Folder("examples beside", ("directoutputconfig.ini", MainIni), ("Examples/a.xml", Mappings)), DofImportMode.Replace));
				// a zip or a folder lists a few of its examples folders, and counts the rest
				_importer.Limits.MaxEntries = 5000;
				var sets = new[] { ("directoutputconfig.ini", MainIni) }.Concat(Enumerable.Range(0, 12).Select(i => ($"Set{i:00}/Examples/a.xml", Mappings))).ToArray();
				foreach (var import in new[] { Zip("example sets.zip", sets), Folder("example sets", sets) }) {
					report = Accepted(_importer.Import(import, DofImportMode.Replace));
					Assert.That(report.Entries.Count(e => e.Message.EndsWith(": it holds DOF's examples.", StringComparison.Ordinal)), Is.EqualTo(10), report.ToString());
					Assert.That(Has(report, DofReportSeverity.Info, "Skipped 2 more folders of DOF's examples."), Is.True, report.ToString());
				}
			} finally {
				_importer.Limits.MaxFileBytes = 64L * 1024 * 1024;
				_importer.Limits.MaxEntries = 5000;
				_importer.Limits.MaxDepth = 8;
			}
		}

		[Test]
		public void RejectsAnImportWithoutIniFiles()
		{
			Rejected(_importer.Import(Zip("none.zip", ("tablemappings.xml", Mappings))), "no DOF ini file");
			Rejected(_importer.Import(Zip("notini.zip", ("directoutputconfig.ini", "just text"))), "[Config DOF]");
			Rejected(_importer.Import(Path.Combine(_dir, "missing.zip")), "does not exist");
		}

		[Test]
		public void ImportsLegacyLedControlFiles()
		{
			var legacy = "[Colors LedWiz]\r\nRed=48,0,0\r\n\r\n[Config outs]\r\nafm,S1\r\n";
			var report = Accepted(_importer.Import(Zip("legacy.zip", ("ledcontrol.ini", legacy), ("ledcontrol2.ini", legacy))));
			Assert.That(Has(report, DofReportSeverity.Warning, "no [version] section"), Is.True);
			Assert.That(Has(report, DofReportSeverity.Info, "libdof reads 2 table rows for 2 devices"), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).Rows, Is.EqualTo(new[] { new DofRomRow(1, "afm"), new DofRomRow(2, "afm") }));

			// Next to current files, legacy ones are skipped as libdof skips them.
			report = Accepted(_importer.Import(Zip("mixed.zip", ("ledcontrol.ini", legacy), ("directoutputconfig30.ini", MainIni)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "libdof reads ledcontrol ini files only when"), Is.True);
			Assert.That(DofCatalog.Load(_store.Active).Devices.Select(d => d.Number), Is.EqualTo(new[] { 30 }));
		}

		[Test]
		public void ReportsControllersLibdofSkips()
		{
			// libdof skips a controller definition it can't read: the import says which and why, in libdof's
			// words. A type libdof does not support is reported once, as before.
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<PacUIO Name=\"PacUIO 1\" />"
				+ "<LedWiz><Name>LedWiz 1</Name></LedWiz>"
				+ "<PacLed64 Name=\"PacLed64 1\" Id=\"one\" />"
				+ "<LedWiz><Name>LedWiz 2</Name><Number>17</Number></LedWiz>"
				+ "<PacUIO Id=\"0\" />"
				+ "<ArtNet><Name>ArtNet 1</Name><Universe>1</Universe></ArtNet>"
				+ "<Custom><Name>Custom 1</Name></Custom>"
				+ "</OutputControllers></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("skipped",
				("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("cabinet.xml", cabinet), ("directoutputconfig.ini", MainIni))));
			var skipped = report.Entries.Where(e => e.Message.Contains("libdof can't read")).Select(e => (e.Severity, e.Topic, e.Message)).ToList();
			Assert.That(skipped, Is.EqualTo(new[] {
				(DofReportSeverity.Warning, DofReportTopic.Unsupported, "cabinet.xml: PacUIO 1 is a PacUIO libdof can't read (no Id); this controller definition is skipped."),
				(DofReportSeverity.Warning, DofReportTopic.Unsupported, "cabinet.xml: LedWiz 1 is a LedWiz libdof can't read (no Number); this controller definition is skipped."),
				(DofReportSeverity.Warning, DofReportTopic.Unsupported, "cabinet.xml: PacLed64 1 is a PacLed64 libdof can't read (Id \"one\" is not a whole number); this controller definition is skipped."),
				(DofReportSeverity.Warning, DofReportTopic.Unsupported, "cabinet.xml: LedWiz 2 is a LedWiz libdof can't read (LedWiz Numbers must be between 1-16. The supplied number 17 is out of range); this controller definition is skipped."),
			}), report.ToString());
			Assert.That(report.Entries.Count(e => e.Message.Contains("Custom 1")), Is.EqualTo(1), report.ToString());
			Assert.That(Has(report, DofReportSeverity.Warning, "Custom 1 is a Custom, which libdof does not support; it is skipped."), Is.True, report.ToString());
		}

		[Test]
		public void ReportsIniFilesLibdofSkips()
		{
			// DOF skips an ini file without colours entirely; one is enough to fail the import, one of two is a warning.
			var noColors = "[version]\r\nversion=1\r\n\r\n[Colors DOF]\r\n# none\r\n\r\n[Config DOF]\r\nafm,S1\r\n";
			Rejected(_importer.Import(Zip("alone.zip", ("directoutputconfig.ini", noColors))), "no table rows");
			var report = Accepted(_importer.Import(Zip("pair.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", noColors))));
			Assert.That(Has(report, DofReportSeverity.Warning, "directoutputconfig51.ini has no colours"), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Warning, "libdof reads no table rows from directoutputconfig51.ini"), Is.True);
		}

		[Test]
		public void CatalogMatchesTheRowsLibdofUses()
		{
			// libdof skips device 51 (no colours), so its exact row for afm_113b must not hide device 1's prefix row.
			var noColors = "[version]\r\nversion=1\r\n\r\n[Colors DOF]\r\n# none\r\n\r\n[Config DOF]\r\nafm_113b,S1\r\n";
			Accepted(_importer.Import(Zip("pair.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", noColors))));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.RowsFromLibdof, Is.True);
			Assert.That(catalog.Rows, Is.EqualTo(new[] { new DofRomRow(1, "afm"), new DofRomRow(1, "t2") }));
			Assert.That(catalog.Match("afm_113b"), Is.EqualTo(new[] { new DofRomRow(1, "afm") }));
			Assert.That(catalog.Shadowed("afm_113b"), Is.Empty);
			Assert.That(catalog.Devices.Select(d => d.Number), Is.EqualTo(new[] { 1, 51 }), "the files are still listed");
		}

		[Test]
		public void ReportsRomsAnotherDeviceShadows()
		{
			var report = Accepted(_importer.Import(Zip("shadow.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", Header + "afm_113b,L5\r\n"))));
			var entry = report.Entries.Single(e => e.Topic == DofReportTopic.RomMatching);
			Assert.That(entry.Message, Does.Contain("afm_113b (device 1 row afm)"));
			Assert.That(DofCatalog.Load(_store.Active).Shadowed("afm_113b"), Is.EqualTo(new[] { new DofRomRow(1, "afm") }));

			// One device cannot shadow itself.
			report = Accepted(_importer.Import(Zip("one.zip", ("directoutputconfig.ini", Header + "afm,S1\r\nafm_113b,S2\r\n")), DofImportMode.Replace));
			Assert.That(report.Entries.Any(e => e.Topic == DofReportTopic.RomMatching), Is.False);
		}

		[Test]
		public void SkipsFilesLibdofCannotUse()
		{
			var report = Accepted(_importer.Import(Zip("odd.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfigX.ini", MainIni),
				("__MACOSX/._directoutputconfig.ini", "junk"), (".hidden.xml", Mappings), ("Tablé.xml", TableXml), ("other.xml", "<Something />"))));
			Assert.That(Has(report, DofReportSeverity.Warning, "Skipped directoutputconfigX.ini"), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Warning, "non-ASCII"), Is.True);
			Assert.That(Has(report, DofReportSeverity.Info, "root element <Something>"), Is.True);
			Assert.That(Directory.GetFiles(_store.Active.ConfigDir).Select(Path.GetFileName), Is.EquivalentTo(new[] { "directoutputconfig.ini", DofGlobalConfig.FileName }));
		}

		[Test]
		public void FolderImportDoesNotFollowLinks()
		{
			var outside = Folder("outside", ("directoutputconfig51.ini", SecondIni));
			var folder = Folder("config", ("directoutputconfig.ini", MainIni));
			try {
				Directory.CreateSymbolicLink(Path.Combine(folder, "linked"), outside);
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
				Assert.Ignore("Symbolic links cannot be created here: " + e.Message);
			}
			var report = Accepted(_importer.Import(folder));
			Assert.That(Has(report, DofReportSeverity.Info, "links are not followed"), Is.True);
			Assert.That(DofCatalog.Load(_store.Active).Devices.Select(d => d.Number), Is.EqualTo(new[] { 1 }));
		}

		[Test]
		public void AnImportReplacesTheConfigurationAndLeasesKeepItAlive()
		{
			Accepted(_importer.Import(Zip("1.zip", ("directoutputconfig.ini", MainIni))));
			var first = _store.Active;
			using (var lease = _store.Acquire()) {
				Assert.That(lease.Revision.Id, Is.EqualTo(first.Id));
				Accepted(_importer.Import(Zip("2.zip", ("directoutputconfig.ini", SecondIni))));
				var second = _store.Active;
				Assert.That(Directory.Exists(second.BasePath), Is.True);
				Accepted(_importer.Import(Zip("3.zip", ("directoutputconfig.ini", MainIni))));
				Assert.That(Directory.Exists(first.BasePath), Is.True, "a leased revision is kept");
				Assert.That(Directory.Exists(second.BasePath), Is.False, "replaced, not leased: pruned at once");
			}
			Assert.That(Directory.Exists(first.BasePath), Is.False, "released and not active: pruned");
			Assert.That(Directory.GetDirectories(_store.RevisionsDir).Select(Path.GetFileName), Is.EqualTo(new[] { _store.Active.Id }));
		}

		[Test]
		public void ClearingRemovesTheConfiguration()
		{
			Assert.That(_store.Clear(), Is.False, "nothing to clear");
			Accepted(_importer.Import(Zip("1.zip", ("directoutputconfig.ini", MainIni))));
			var first = _store.Active;
			Assert.That(_store.Clear("not-it"), Is.False, "another configuration than the one expected");
			Assert.That(_store.Active.Id, Is.EqualTo(first.Id));
			using (_store.Acquire()) {
				Assert.That(_store.Clear(first.Id), Is.True);
				Assert.That(_store.Active, Is.Null);
				Assert.That(Directory.Exists(first.BasePath), Is.True, "the game that holds it keeps it");
			}
			Assert.That(Directory.Exists(first.BasePath), Is.False, "released: pruned");
			// an import after it starts from nothing
			Accepted(_importer.Import(Zip("2.zip", ("directoutputconfig.ini", SecondIni))));
			Assert.That(_store.Active, Is.Not.Null);
		}

		[Test]
		public void APreviousRevisionOfAnOlderPlayerIsPruned()
		{
			Accepted(_importer.Import(Zip("1.zip", ("directoutputconfig.ini", MainIni))));
			var first = _store.Active;
			// what the pointer file of an older Player kept: the configuration before, for its undo
			var old = Path.Combine(_store.RevisionsDir, "20200101-000000-0000abcd");
			Directory.CreateDirectory(Path.Combine(old, DofRevision.ConfigFolder));
			File.WriteAllText(Path.Combine(_store.Root, "revisions.txt"), $"active={first.Id}\nprevious=20200101-000000-0000abcd\n");
			Assert.That(_store.Active.Id, Is.EqualTo(first.Id));
			_store.Prune();
			Assert.That(Directory.Exists(old), Is.False);
			Assert.That(Directory.Exists(first.BasePath), Is.True);
		}

		[Test]
		public void TableConfigsAreKeptAsAnInventory()
		{
			Accepted(_importer.Import(Folder("tables", ("directoutputconfig.ini", MainIni), ("table.xml", TableXml))));
			Assert.That(_store.Active.TableConfigs, Is.EqualTo(new[] { "table" }));
		}

		[Test]
		public void ACabinetTheGlobalConfigNamesMustBeImported()
		{
			// Neither another cabinet that happens to be there nor auto-configuration stands in for it.
			var other = Cabinet.Replace("<Name>Test</Name>", "<Name>Other</Name>");
			Rejected(_importer.Import(Folder("other", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("Other.xml", other), ("directoutputconfig.ini", MainIni))), "cabinet.xml");
			Rejected(_importer.Import(Folder("none", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("directoutputconfig.ini", MainIni))), "cabinet.xml");
			Assert.That(_store.Active, Is.Null);

			// A cabinet kept from the previous import is fine (an import that names none configures itself, see above).
			Accepted(_importer.Import(Folder("first", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("cabinet.xml", Cabinet), ("directoutputconfig.ini", MainIni))));
			Accepted(_importer.Import(Folder("update", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("directoutputconfig.ini", MainIni))));
			Assert.That(DofCatalog.Load(_store.Active).Controllers, Is.Not.Empty);

			// But not when the new global config names another cabinet: the kept one is not it.
			var active = _store.Active.Id;
			var otherGlobal = WindowsGlobalConfig.Replace("cabinet.xml", "Other.xml");
			Rejected(_importer.Import(Folder("switch", ("GlobalConfig_B2SServer.xml", otherGlobal), ("directoutputconfig.ini", MainIni))), "Other.xml");
			Assert.That(_store.Active.Id, Is.EqualTo(active));

			// A wildcard is resolved as libdof resolves it, against the files the import ends with.
			var tournament = WindowsGlobalConfig.Replace("cabinet.xml", "Tournament-*.xml");
			Rejected(_importer.Import(Folder("wildcard", ("GlobalConfig_B2SServer.xml", tournament), ("directoutputconfig.ini", MainIni))), "Tournament-*.xml");
			Assert.That(_store.Active.Id, Is.EqualTo(active));
		}

		[Test]
		public void ACabinetPatternWithWildcardsPicksTheFileItMatches()
		{
			var pattern = WindowsGlobalConfig.Replace("cabinet.xml", "Cab*.xml");
			var other = Cabinet.Replace("<Name>Test</Name>", "<Name>Other</Name>");
			Accepted(_importer.Import(Folder("one", ("GlobalConfig_B2SServer.xml", pattern), ("Cabinet-Home.xml", Cabinet), ("Other.xml", other), ("directoutputconfig.ini", MainIni))));
			Assert.That(Path.GetFileName(XDocument.Load(_store.Active.GlobalConfigFile).Root.Element("CabinetConfigFilePattern").Value), Is.EqualTo("Cabinet-Home.xml"));
			// Two matches: libdof would take whichever its folder listing has first.
			Rejected(_importer.Import(Folder("two", ("GlobalConfig_B2SServer.xml", pattern), ("Cabinet-Home.xml", Cabinet), ("Cabinet-Club.xml", other), ("directoutputconfig.ini", MainIni))), "several cabinet files");
		}

		[Test]
		public void TheKeptGlobalConfigPicksTheCabinetOfAMerge()
		{
			var home = WindowsGlobalConfig.Replace("cabinet.xml", "Home-*.xml");
			var updated = Cabinet.Replace("<Name>Test</Name>", "<Name>Updated</Name>");
			var other = Cabinet.Replace("<Name>Test</Name>", "<Name>Other</Name>");
			Accepted(_importer.Import(Folder("first", ("GlobalConfig_B2SServer.xml", home), ("Home-A.xml", Cabinet), ("directoutputconfig.ini", MainIni))));
			// The update has no global config: the kept one's pattern picks the new Home-A.xml, not the Cabinet.xml next to it.
			var report = Accepted(_importer.Import(Folder("update", ("Home-A.xml", updated), ("Cabinet.xml", other))));
			Assert.That(Has(report, DofReportSeverity.Info, "Skipped Cabinet.xml"), Is.True, report.ToString());
			Assert.That(Path.GetFileName(XDocument.Load(_store.Active.GlobalConfigFile).Root.Element("CabinetConfigFilePattern").Value), Is.EqualTo("Home-A.xml"));
			Assert.That(File.ReadAllText(Path.Combine(_store.Active.ConfigDir, "Home-A.xml")), Does.Contain("<Name>Updated</Name>"));
			Assert.That(File.Exists(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")), Is.False);
		}

		[Test]
		public void ACabinetNamedLikeTheGlobalConfigIsRejected()
		{
			// The player writes its own global config under that name, which would replace the cabinet.
			Rejected(_importer.Import(Folder("clash", ("GlobalConfig_B2SServer.xml", Cabinet), ("directoutputconfig.ini", MainIni))), "the name of the global config");
			Assert.That(_store.Active, Is.Null);
		}

		[Test]
		public void SerialPortsOfACabinetWithAnUpperCaseExtension()
		{
			// libdof opens the ports of Cabinet.XML as well; a lease list that missed them would let DOF open unleased ports.
			Accepted(_importer.Import(Folder("upper", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("Cabinet.XML", Cabinet), ("directoutputconfig.ini", MainIni))));
			Assert.That(Directory.GetFiles(_store.Active.ConfigDir).Select(Path.GetFileName), Does.Contain("Cabinet.XML"));
			Assert.That(_store.Active.ReadSerialPorts(), Is.EqualTo(new[] { "COM3", "COM5" }));
		}

		[Test]
		public void RevisionNamesAreNeverReused()
		{
			// A prune that listed a deleted revision must not find a new one under its name, even within the same second.
			var first = _store.CreateRevision();
			_store.Discard(first);
			var second = _store.CreateRevision();
			var third = _store.CreateRevision();
			Assert.That(new[] { first.Id, second.Id, third.Id }.Distinct().Count(), Is.EqualTo(3));
			_store.Discard(second);
			_store.Discard(third);
		}

		[Test]
		public void AnImportInProgressIsNotPruned()
		{
			Accepted(_importer.Import(Zip("1.zip", ("directoutputconfig.ini", MainIni))));
			var lease = _store.Acquire();
			var revision = _store.CreateRevision();
			// A game ends while the import writes and checks its revision.
			lease.Dispose();
			_store.Prune();
			Assert.That(Directory.Exists(revision.BasePath), Is.True);
			_store.Discard(revision);
			Assert.That(Directory.Exists(revision.BasePath), Is.False);
		}

		[Test]
		public void AFailedActivationKeepsTheActiveRevision()
		{
			Accepted(_importer.Import(Zip("1.zip", ("directoutputconfig.ini", MainIni))));
			var first = _store.Active.Id;
			// The pointer file cannot be written.
			Directory.CreateDirectory(Path.Combine(_store.Root, "revisions.txt.tmp"));
			Directory.CreateDirectory(Path.Combine(_store.Root, "previous.tmp"));
			var report = _importer.Import(Zip("2.zip", ("directoutputconfig.ini", SecondIni)));
			Assert.That(report.Accepted, Is.False, report.ToString());
			Assert.That(report.RejectionReason, Does.Contain("failed"));
			Assert.That(_store.Active?.Id, Is.EqualTo(first), "the active revision is untouched and still there");
			Assert.That(Directory.GetDirectories(Path.Combine(_store.Root, "revisions")).Select(Path.GetFileName), Is.EqualTo(new[] { first }));
		}

		[Test]
		public void ReplacingTheShapesBitmapAlone()
		{
			Accepted(_importer.Import(Zip("shapes.zip", ("directoutputconfig.ini", MainIni), ("DirectOutputShapes.xml", Shapes), ("DirectOutputShapes.png", "old"))));
			var png = Path.Combine(_dir, "DirectOutputShapes.png");
			File.WriteAllText(png, "new");
			var report = Accepted(_importer.Import(png));
			Assert.That(File.ReadAllText(Path.Combine(_store.Active.ConfigDir, "DirectOutputShapes.png")), Is.EqualTo("new"));
			Assert.That(Has(report, DofReportSeverity.Warning, "is missing"), Is.False, report.ToString());
		}

		[Test]
		public void ReplacingTheShapesXmlAloneKeepsItsBitmap()
		{
			Accepted(_importer.Import(Zip("shapes.zip", ("directoutputconfig.ini", MainIni), ("DirectOutputShapes.xml", Shapes), ("DirectOutputShapes.png", "old"))));
			var xml = Path.Combine(_dir, "DirectOutputShapes.xml");
			File.WriteAllText(xml, Shapes.Replace("<Shapes />", "<Shapes></Shapes>"));
			var report = Accepted(_importer.Import(xml));
			Assert.That(File.ReadAllText(Path.Combine(_store.Active.ConfigDir, "DirectOutputShapes.png")), Is.EqualTo("old"));
			Assert.That(Has(report, DofReportSeverity.Warning, "is missing"), Is.False, report.ToString());
		}

		[Test]
		public void ImportsTableMappingsWithAnyExtension()
		{
			var report = Accepted(_importer.Import(Zip("mappings.zip", ("directoutputconfig.ini", MainIni), ("tablemappings.txt", Mappings), ("tablemappings.bak", "not xml"))));
			Assert.That(Has(report, DofReportSeverity.Info, "imported as tablemappings.xml"), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).TableMappings, Is.EqualTo(new[] { new KeyValuePair<string, string>("Attack From Mars", "afm") }));
			Assert.That(Directory.GetFiles(_store.Active.ConfigDir, "tablemappings.*").Select(Path.GetFileName), Is.EqualTo(new[] { "tablemappings.xml" }));
		}

		[Test]
		public void StagingStaysInsideItsFolder()
		{
			var root = Path.Combine(_dir, "staging");
			Assert.That(DofImporter.IsInside(root, Path.Combine(root, "a", "b.ini")), Is.True);
			Assert.That(DofImporter.IsInside(root, Path.Combine(root, "..", "b.ini")), Is.False);
			Assert.That(DofImporter.IsInside(root, root + "-other" + Path.DirectorySeparatorChar + "b.ini"), Is.False);
			Assert.That(DofImporter.IsInside(root, root), Is.False);
		}

		[Test, Platform(Exclude = "Win")]
		public void FolderImportKeepsBackslashesInUnixNames()
		{
			var folder = Folder("unix", ("directoutputconfig.ini", MainIni));
			// One file name, not a path: copied by its separators, "..\..\" would leave the staging folder.
			File.WriteAllText(Path.Combine(folder, "..\\..\\..\\directoutputconfig51.ini"), SecondIni);
			var report = Accepted(_importer.Import(folder));
			Assert.That(Has(report, DofReportSeverity.Info, "backslash"), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).Devices.Select(d => d.Number), Is.EqualTo(new[] { 1 }));
			Assert.That(File.Exists(Path.Combine(_store.Root, "directoutputconfig51.ini")), Is.False);
		}

		[Test]
		public void GlobalConfigUsesPathsLibdofCanOpen()
		{
			var store = new DofConfigStore(Path.Combine(_dir, "Jürgen", "store"));
			Directory.CreateDirectory(store.Root);
			if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)) {
				try {
					DofPaths.ToNative(store.Root);
				} catch (DofException) {
					Assert.Ignore("This volume has no short (8.3) names.");
				}
			} else {
				Assert.Ignore("Only Windows opens files through a code page.");
			}
			Accepted(new DofImporter(store).Import(Folder("cab", ("cabinet.xml", Cabinet), ("directoutputconfig.ini", MainIni))));
			var global = XDocument.Load(store.Active.GlobalConfigFile).Root;
			foreach (var element in new[] { "IniFilesPath", "CabinetConfigFilePattern" }) {
				Assert.That(DofPaths.IsAscii(global.Element(element).Value), Is.True, global.Element(element).Value);
			}
		}

		[Test]
		public void BuildsAGameCopyWithTheUsersTriggers()
		{
			Accepted(_importer.Import(Zip("config.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni),
				("DirectOutputShapes.xml", Shapes), ("DirectOutputShapes.png", "png"))));
			var revision = _store.Active;
			var catalog = DofCatalog.Load(revision);
			var problems = new List<string>();
			Assert.That(DofGameConfig.Build(revision, catalog, _store.Root, catalog.Match("afm_113b"), DofGameTriggers.None.With("t2", 1, 2, "S9"), problems),
				Is.Null, "another game's triggers leave the revision to the game");

			var triggers = DofGameTriggers.None.With("afm", 1, 2, "S7 500").With("afm", 51, 3, "L9").With("afm", 1, 1, "");
			var basePath = DofGameConfig.Build(revision, catalog, _store.Root, catalog.Match("afm_113b"), triggers, problems);
			Assert.That(problems, Is.Empty);
			var config = Path.Combine(basePath, DofRevision.ConfigFolder);
			Assert.That(File.ReadAllText(Path.Combine(config, "directoutputconfig.ini")), Does.Contain("\r\nafm,0,S7 500\r\nt2,S3,0\r\n"));
			Assert.That(File.ReadAllText(Path.Combine(config, "directoutputconfig51.ini")), Does.Contain("\r\nafm,L5,0,L9\r\n"), "0s up to the toy");
			Assert.That(File.ReadAllText(Path.Combine(revision.ConfigDir, "directoutputconfig.ini")), Does.Contain("afm,S1,S2"), "the revision as it was imported");
			Assert.That(File.Exists(Path.Combine(config, "DirectOutputShapes.png")), Is.True);
			var global = XDocument.Load(Path.Combine(config, DofGlobalConfig.FileName)).Root;
			Assert.That(global.Element("IniFilesPath").Value, Is.EqualTo(DofPaths.ToNative(config)));
			Assert.That(global.Element("ShapeDefinitionFilePattern").Value, Is.EqualTo(Path.Combine(DofPaths.ToNative(config), "DirectOutputShapes.xml")));

			// libdof runs with it, confined to the copy
			using (var dof = DofInstance.Create(basePath)) {
				dof.Init(null, "afm_113b");
				dof.Finish();
			}

			// a row that changed since: what can't be made is said, the rest is made
			triggers = DofGameTriggers.None.With("afm", 1, 2, "S7").With("afm", 51, 2, "L1");
			File.WriteAllText(Path.Combine(revision.ConfigDir, "directoutputconfig51.ini"), Header + "afm,L5 Red\r\n");
			basePath = DofGameConfig.Build(revision, DofCatalog.Load(revision), _store.Root, catalog.Match("afm"), triggers, problems);
			Assert.That(problems, NUnit.Framework.Has.Count.EqualTo(1));
			Assert.That(problems[0], Does.Contain("Device 51, port 2"));
			Assert.That(File.ReadAllText(Path.Combine(basePath, DofRevision.ConfigFolder, "directoutputconfig.ini")), Does.Contain("afm,S1,S7"));
			// a toy an import made an RGB one fires in white; a colour on a toy of one output is said and left out
			triggers = DofGameTriggers.None.With("afm", 51, 1, "L1").With("afm", 1, 2, "S7 Red").With("afm", 51, 2, "L2");
			problems.Clear();
			basePath = DofGameConfig.Build(revision, DofCatalog.Load(revision), _store.Root, catalog.Match("afm"), triggers, problems);
			Assert.That(File.ReadAllText(Path.Combine(basePath, DofRevision.ConfigFolder, "directoutputconfig51.ini")), Does.Contain("\r\nafm,L1 #FFFFFF\r\n"));
			Assert.That(problems, NUnit.Framework.Has.Count.EqualTo(2), string.Join("\n", problems));
			Assert.That(problems, NUnit.Framework.Has.Some.Contains("Device 1, port 2").And.Some.Contains("takes one output"));
			Assert.That(problems, NUnit.Framework.Has.Some.Contains("Device 51, port 2").And.Some.Contains("part of an RGB toy"), "its green is changed with the toy");
			DofGameConfig.Delete(_store.Root);
			Assert.That(Directory.Exists(basePath), Is.False);
		}

		[Test]
		public void BuildsAGameCopyThatFiresTheToysTheUserAdded()
		{
			Accepted(_importer.Import(Zip("config.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni),
				("DirectOutputShapes.xml", Shapes), ("DirectOutputShapes.png", "png"))));
			var revision = _store.Active;
			var catalog = DofCatalog.Load(revision);
			var gear = DofToyNames.FirstPort;
			var lamp = gear + 1;
			var names = DofToyNames.None.With(1, gear, "Gear motor").With(1, lamp, "Lamp", true);
			var triggers = DofGameTriggers.None.With("afm", 1, gear, "S28").With("afm", 1, lamp, "L5 Red");
			var problems = new List<string>();
			var basePath = DofGameConfig.Build(revision, catalog, _store.Root, catalog.Match("afm_113b"), triggers, problems, names);
			Assert.That(problems, Is.Empty, string.Join(Environment.NewLine, problems));
			var row = DofIniRow.Read(Path.Combine(basePath, DofRevision.ConfigFolder, "directoutputconfig.ini"), "afm");
			Assert.That(row.SettingOf(gear, 1), Is.EqualTo("S28"));
			Assert.That(row.SettingOf(lamp, 3), Is.EqualTo("L5 Red"), "an RGB toy, on its port and the next two");
			using (var dof = DofInstance.Create(basePath)) {
				dof.Init(null, "afm_113b");
				dof.Finish();
			}

			// without the names, the colour doesn't fit a port of one output
			problems.Clear();
			DofGameConfig.Build(revision, catalog, _store.Root, catalog.Match("afm_113b"), triggers, problems);
			Assert.That(problems, NUnit.Framework.Has.Some.Contains($"Device 1, port {lamp}").And.Some.Contains("takes one output"));
			DofGameConfig.Delete(_store.Root);
		}

		[Test]
		public void ReportsTheSourceAndWhatItHeld()
		{
			var folder = Folder("Config", ("directoutputconfig.ini", MainIni), ("cabinet.xml", Cabinet), ("notes.txt", "hi"));
			var report = Accepted(_importer.Import(folder, DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, $"Imported from {Path.GetFullPath(folder)}."), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Info, "Found 2 files: cabinet.xml, directoutputconfig.ini."), Is.True, report.ToString());
			Assert.That(_store.Active.ReadReport(), Does.Contain("Imported from " + Path.GetFullPath(folder)));
		}

		[Test]
		public void WarnsWhenAFolderDropsTheIniFilesOfAZip()
		{
			Accepted(_importer.Import(Zip("config.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni))));
			// an old folder with a ledcontrol file and a cabinet, imported over the zip's files
			var report = Accepted(_importer.Import(Folder("Config64", ("ledcontrol.ini", MainIni), ("cabinet.xml", Cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, "directoutputconfig.ini, directoutputconfig51.ini of the previous one (config.zip) are no longer used"), Is.True, report.ToString());

			// a merge keeps what it doesn't bring, and a replace that brings the same files drops nothing
			report = Accepted(_importer.Import(Zip("again.zip", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni))));
			Assert.That(Has(report, DofReportSeverity.Warning, "no longer used"), Is.False, report.ToString());
			report = Accepted(_importer.Import(Folder("Same", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni), ("cabinet.xml", Cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, "no longer used"), Is.False, report.ToString());

			// a cabinet the replacing folder lacks is said too
			report = Accepted(_importer.Import(Folder("NoCabinet", ("directoutputconfig.ini", MainIni), ("directoutputconfig51.ini", SecondIni)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, "its cabinet file of the previous one"), Is.True, report.ToString());
		}

		[Test]
		public void AFolderWithOnlyTheCabinetSaysToImportTheFile()
		{
			var cabinetOnly = Folder("Config", ("cabinet.xml", Cabinet), ("Examples/directoutputconfig.ini", MainIni));
			// nothing active yet: only the reason
			var report = Rejected(_importer.Import(cabinetOnly, DofImportMode.Replace), "has no DOF ini file");
			Assert.That(report.RejectionReason, Does.Not.Contain("import cabinet.xml itself"));
			Accepted(_importer.Import(Zip("config.zip", ("directoutputconfig.ini", MainIni))));
			report = Rejected(_importer.Import(cabinetOnly, DofImportMode.Replace), "import cabinet.xml itself instead of the folder");
			// a rejected import replaced nothing
			Assert.That(Has(report, DofReportSeverity.Warning, "no longer used"), Is.False, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Info, "Found 1 file: cabinet.xml."), Is.True, report.ToString());
			// and that works
			Accepted(_importer.Import(Path.Combine(cabinetOnly, "cabinet.xml")));
			Assert.That(DofCatalog.Load(_store.Active).HasCabinet, Is.True);
		}

		[Test]
		public void WarnsAboutACabinetDeviceWithoutIni()
		{
			// the cabinet sets up device 1 (Cabinet) and device 30, but the configuration only has device 51
			var cabinet = Cabinet.Replace("</Toys>", "<LedWizEquivalent><Name>LedWizEquivalent 30</Name><LedWizNumber>30</LedWizNumber><Outputs /></LedWizEquivalent></Toys>");
			var report = Accepted(_importer.Import(Folder("Config", ("directoutputconfig51.ini", SecondIni), ("cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, DofCatalog.CabinetDeviceWithoutIni(1, false)), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Warning, DofCatalog.CabinetDeviceWithoutIni(30, false)), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).CabinetDevicesWithoutIni, Is.EqualTo(new[] { 1, 30 }));

			// a legacy ledcontrol.ini is device 1
			report = Accepted(_importer.Import(Folder("Legacy", ("ledcontrol.ini", MainIni), ("cabinet.xml", Cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, "but no ini file is device"), Is.False, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).CabinetDevicesWithoutIni, Is.Empty);
			// and next to ledcontrol files the missing device is named as one: a directoutputconfig file would hide them all
			report = Accepted(_importer.Import(Folder("Legacy30", ("ledcontrol.ini", MainIni), ("cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, DofCatalog.CabinetDeviceWithoutIni(30, true)), Is.True, report.ToString());
			Assert.That(DofCatalog.CabinetDeviceWithoutIni(30, true), Does.Contain("(ledcontrol30.ini)"));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.LegacyInis, Is.True);
			Assert.That(catalog.CabinetDevicesWithoutIni, Is.EqualTo(new[] { 30 }));
		}
	}
}
