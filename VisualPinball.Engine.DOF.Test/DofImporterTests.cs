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
			+ "<Toys><LedWizEquivalent><Name>LedWizEquivalent 1</Name><LedWizNumber>1</LedWizNumber><Outputs /></LedWizEquivalent><AnalogAlphaToy><Name>Lamp</Name></AnalogAlphaToy><RGBAToy><Name>Rgb</Name></RGBAToy><Shaker><Name>Shaker</Name></Shaker></Toys></Cabinet>\r\n";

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
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Name>Left</Name><Number>1</Number></LedWiz></OutputControllers>"
				+ "<Toys><Shaker><Name>Left.Custom</Name><OutputName>LedWiz 02.05</OutputName></Shaker></Toys></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("cabinet", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Cabinet.xml names Left without connecting it to directoutputconfig.ini, so VPE connected them"), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).EquivalentDevices, Is.EqualTo(new[] { 1 }));
		}

		[Test]
		public void ConnectsTheBoardsTheCabinetNamesToTheirIniFiles()
		{
			// With DOF's own setup off, which keeps the boards in the cabinet file: LedWiz 1 named without an equivalent; LedWiz 2
			// with a toy on one of its outputs; a PacDrive by its default name
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Name>Left</Name><Number>1</Number></LedWiz><LedWiz><Number>2</Number></LedWiz><PacDrive /></OutputControllers>"
				+ "<Toys><Shaker><Name>Shaker</Name><OutputName>LedWiz 02.05</OutputName></Shaker></Toys></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("cabinet", ("directoutputconfig.ini", MainIni), ("directoutputconfig2.ini", SecondIni),
				("directoutputconfig19.ini", SecondIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Cabinet.xml names Left without connecting it to directoutputconfig.ini, so VPE connected them"), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Info, "Cabinet.xml names PacDrive without connecting it to directoutputconfig19.ini"), Is.True, report.ToString());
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
		public void ConnectsAPacBoardWithAHexadecimalId()
		{
			// libdof reads a Pac board's Id as tinyxml2 reads an int attribute, hexadecimal included
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<PacLed64 Id=\" 0x2\" /></OutputControllers></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("cabinet", ("directoutputconfig21.ini", MainIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Cabinet.xml names PacLed64 2 without connecting it to directoutputconfig21.ini"), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).EquivalentDevices, Is.EqualTo(new[] { 21 }));
		}

		[Test]
		public void ReadsBoardNumbersAsLibdofDoes()
		{
			// a Pac board's Id, as the player's libdof reads it: the whole text, decimal or hexadecimal after 0x
			Assert.That(DofXml.AttributeNumber(" 0x1F "), Is.EqualTo(31));
			Assert.That(DofXml.AttributeNumber("0X2"), Is.EqualTo(2));
			Assert.That(DofXml.AttributeNumber("+3"), Is.EqualTo(3));
			Assert.That(DofXml.AttributeNumber("12abc"), Is.EqualTo(-1), "libdof doesn't load a board whose number only starts with one");
			Assert.That(DofXml.AttributeNumber("0x1z"), Is.EqualTo(-1));
			Assert.That(DofXml.AttributeNumber("0x"), Is.EqualTo(-1));
			Assert.That(DofXml.AttributeNumber("abc"), Is.EqualTo(-1));
			Assert.That(DofXml.AttributeNumber(null), Is.EqualTo(-1));
			// the others' Number: decimal only
			Assert.That(DofXml.ElementNumber(" 3\n"), Is.EqualTo(3));
			Assert.That(DofXml.ElementNumber("-3"), Is.EqualTo(-3));
			Assert.That(DofXml.ElementNumber("0x2"), Is.EqualTo(-1));
			Assert.That(DofXml.ElementNumber("2.5"), Is.EqualTo(-1));
			Assert.That(DofXml.ElementNumber("+-5"), Is.EqualTo(-1));
			Assert.That(DofXml.ElementNumber("-"), Is.EqualTo(-1));
		}

		// A cabinet file of an older setup: boards DOF sets up itself, and an LED strip only a cabinet file sets up.
		private static readonly string OldSetup = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Old</Name><OutputControllers>"
			// named only: DOF sets it up itself
			+ "<LedWiz><Name>Left</Name><Number>1</Number></LedWiz>"
			// with the equivalent DOF adds itself
			+ "<LedWiz><Number>2</Number></LedWiz>"
			// named by its unit only, which keeps DOF from setting it up
			+ "<Pinscape><Number>1</Number></Pinscape>"
			// with a setting of its own
			+ "<LedWiz><Number>3</Number><MinCommandIntervalMs>2</MinCommandIntervalMs></LedWiz>"
			// with a toy on its outputs
			+ "<PacDrive />"
			+ "<TeensyStripController><Name>Teensy</Name><ComPortName>COM5</ComPortName></TeensyStripController></OutputControllers><Toys>"
			+ "<Shaker><Name>Shaker</Name><OutputName>PacDrive.05</OutputName></Shaker>"
			+ "<LedStrip><Name>Strip</Name><Width>1</Width><Height>8</Height><OutputControllerName>Teensy</OutputControllerName><FirstLedNumber>1</FirstLedNumber></LedStrip>"
			+ "<LedWizEquivalent><Name>Strip Equivalent</Name><LedWizNumber>30</LedWizNumber><Outputs>"
			+ "<LedWizEquivalentOutput><OutputName>Strip</OutputName><LedWizEquivalentOutputNumber>1</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"
			+ "</Outputs></LedWizEquivalent>"
			// after the strip's, where DOF adds its own too
			+ OwnEquivalent("LedWiz 02", 2, 32) + "</Toys></Cabinet>\r\n";

		/// <summary>
		/// The LedWiz equivalent DOF adds itself for a board: all its outputs on their own numbers, written as DOF and the
		/// Config Tool write them, by turns.
		/// </summary>
		private static string OwnEquivalent(string board, int device, int outputs, string name = null)
		{
			var text = new StringBuilder($"<LedWizEquivalent><Name>{name ?? board + " Equivalent"}</Name><LedWizNumber>{device}</LedWizNumber><Outputs>");
			for (var i = 1; i <= outputs; i++) {
				var output = $"{board}.{i:00}";
				text.Append($"<LedWizEquivalentOutput><OutputName>{(i % 2 == 1 ? board + "\\" + output : output)}</OutputName><LedWizEquivalentOutputNumber>{i}</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>");
			}
			return text.Append("</Outputs></LedWizEquivalent>").ToString();
		}

		// What leaving the boards of a cabinet file to DOF would take out of it.
		private IReadOnlyList<string> HandedOver(string cabinet)
		{
			var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".xml");
			File.WriteAllText(path, "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name>" + cabinet + "</Cabinet>\r\n");
			return DofImporter.PlanLeavingBoardsToDof(path).Boards;
		}

		[Test]
		public void KeepsTheBoardsDofWouldSetUpDifferently()
		{
			const string ledWiz = "<OutputControllers><LedWiz><Number>2</Number></LedWiz></OutputControllers>";
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 02", 2, 32) + "</Toys>"), Is.EqualTo(new[] { "LedWiz 02" }));
			// DOF maps all 32 outputs: one this one leaves out would start to fire
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 02", 2, 31) + "</Toys>"), Is.Empty);
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 02", 2, 32).Replace("<LedWizEquivalentOutputNumber>32<", "<LedWizEquivalentOutputNumber>31<") + "</Toys>"), Is.Empty);
			// output names as libdof finds them, with a slash too
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 02", 2, 32).Replace("LedWiz 02\\", "LedWiz 02/") + "</Toys>"), Is.EqualTo(new[] { "LedWiz 02" }));
			// read as libdof reads them: the text up to a comment, which maps output 32 to port 3 here
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 02", 2, 32).Replace("<OutputName>LedWiz 02.32<", "<OutputName>LedWiz 02.3<!-- 32 -->2<") + "</Toys>"), Is.Empty);
			// another equivalent of the device, whose number libdof reads as 2 too, would map it instead
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 02", 2, 32) + OwnEquivalent("Other", 2, 8, "Other Equivalent").Replace("<LedWizNumber>2<", "<LedWizNumber>2old<") + "</Toys>"), Is.Empty);
		}

		[Test]
		public void KeepsTheBoardsAToyUses()
		{
			const string left = "<OutputControllers><LedWiz><Name>Left</Name><Number>1</Number></LedWiz></OutputControllers>";
			Assert.That(HandedOver(left), Is.EqualTo(new[] { "Left" }));
			// by every name libdof finds an output with
			Assert.That(HandedOver(left + "<Toys><Shaker><Name>Shaker</Name><OutputName>Left/Left.03</OutputName></Shaker></Toys>"), Is.Empty);
			Assert.That(HandedOver(left + "<Toys><Shaker><Name>Shaker</Name><OutputName>Left.3</OutputName></Shaker></Toys>"), Is.Empty);
			// a toy on the name DOF gives the board, which finds nothing now, would find it once DOF set it up
			Assert.That(HandedOver(left + "<Toys><Shaker><Name>Shaker</Name><OutputName>LedWiz 01.04</OutputName></Shaker></Toys>"), Is.Empty);
			// after a slash, whatever comes before it
			Assert.That(HandedOver(left + "<Toys><Shaker><Name>Shaker</Name><OutputName>Other/Left.01</OutputName></Shaker></Toys>"), Is.Empty);
			// an LED strip on the controller itself
			Assert.That(HandedOver("<OutputControllers><Pinscape><Name>Pin</Name><Number>1</Number></Pinscape></OutputControllers>"
				+ "<Toys><LedStrip><Name>Strip</Name><OutputControllerName>Pin</OutputControllerName></LedStrip></Toys>"), Is.Empty);
			// by the whole name first, which may have a slash itself
			Assert.That(HandedOver("<OutputControllers><LedWiz><Name>Left/Back</Name><Number>1</Number></LedWiz></OutputControllers>"
				+ "<Toys><Shaker><Name>Shaker</Name><OutputName>Left/Back.01</OutputName></Shaker></Toys>"), Is.Empty);
			// and a slash in any board's name leaves them all, as an output name may find one or another then
			Assert.That(HandedOver("<OutputControllers><LedWiz><Name>Left/Back</Name><Number>1</Number></LedWiz><LedWiz><Name>Back</Name><Number>2</Number></LedWiz></OutputControllers>"), Is.Empty);
			// with the text before an element in it, which libdof reads
			Assert.That(HandedOver(left + "<Toys><Shaker><Name>Shaker</Name><OutputName>Left.01<Note /></OutputName></Shaker></Toys>"), Is.Empty);
			// but not what only starts with its name, nor what isn't an output
			Assert.That(HandedOver(left + "<Toys><Shaker><Name>Shaker</Name><OutputName>Left.Right.01</OutputName></Shaker>"
				+ "<LedStrip><Name>Strip</Name><FadingCurveName>Left</FadingCurveName></LedStrip></Toys>"), Is.EqualTo(new[] { "Left" }));
		}

		[Test]
		public void KeepsTheBoardsDofCouldNotNameAsItDoes()
		{
			// DOF names the board LedWiz 01 and its equivalent LedWiz 01 Equivalent, and adds neither where the name is taken
			const string left = "<OutputControllers><LedWiz><Name>Left</Name><Number>1</Number></LedWiz>";
			Assert.That(HandedOver(left + "</OutputControllers><Toys>" + OwnEquivalent("Left", 1, 32) + "</Toys>"), Is.EqualTo(new[] { "Left" }));
			Assert.That(HandedOver(left + "</OutputControllers><Toys>" + OwnEquivalent("Left", 1, 32)
				+ "<Shaker><Name>LedWiz 01 Equivalent</Name><OutputName>Right.01</OutputName></Shaker></Toys>"), Is.Empty);
			Assert.That(HandedOver(left + "<LedWiz><Name>LedWiz 01</Name><Number>2</Number><MinCommandIntervalMs>2</MinCommandIntervalMs></LedWiz></OutputControllers>"), Is.Empty);
			// nor where another board of its type and number stays, which keeps DOF from setting the unit up
			Assert.That(HandedOver(left + "<LedWiz><Name>Right</Name><Number>1</Number><MinCommandIntervalMs>2</MinCommandIntervalMs></LedWiz></OutputControllers>"), Is.Empty);
			// libdof has one PacDrive, whatever the ids say
			Assert.That(HandedOver("<OutputControllers><PacDrive Id=\"1\" /><PacDrive Id=\"2\"><MinUpdateIntervalMs>5</MinUpdateIntervalMs></PacDrive></OutputControllers>"), Is.Empty);
			// also where no toy uses the board: VPE connects it as Left Equivalent while the file names it
			Assert.That(HandedOver(left + "</OutputControllers><Toys><Shaker><Name>LedWiz 01 Equivalent</Name><OutputName>Right.01</OutputName></Shaker></Toys>"), Is.Empty);
			// nor loads a board whose number isn't one of its type, which the import says while the file names it
			Assert.That(HandedOver("<OutputControllers><LedWiz><Number>1old</Number></LedWiz><PacLed64 Id=\"2.5\" /><LedWiz><Number>17</Number></LedWiz>"
				+ "<PacLed64 Id=\"5\" /><DudesCab><Number>6</Number></DudesCab></OutputControllers>"), Is.Empty);
		}

		[Test]
		public void KeepsWhatDofWouldRouteDifferently()
		{
			// two boards of one name: libdof finds the first by an output named by it, so DOF's own unit 2 would take what
			// unit 1 took before
			Assert.That(HandedOver("<OutputControllers><LedWiz><Name>Left</Name><Number>1</Number></LedWiz><LedWiz><Name>Left</Name><Number>2</Number></LedWiz></OutputControllers>"
				+ "<Toys>" + OwnEquivalent("Left", 2, 32, "Left Equivalent 1") + "</Toys>"), Is.Empty);
			// by the name libdof gives it, its default one for white space only
			Assert.That(HandedOver("<OutputControllers><LedWiz><Name><![CDATA[ ]]></Name><Number>1</Number></LedWiz><LedWiz><Name>LedWiz 01</Name><Number>2</Number></LedWiz></OutputControllers>"
				+ "<Toys>" + OwnEquivalent("LedWiz 01", 2, 32, "LedWiz 01 Equivalent 1") + "</Toys>"), Is.Empty);

			// an LED strip, also one DOF makes itself, takes the brightness schedule the file sets by the device of the first
			// equivalent, which DOF adding its own after the others would change
			const string strip = "<LedStrip><Name>Strip</Name><Width>1</Width><Height>8</Height></LedStrip>";
			var custom = OwnEquivalent("Strip", 30, 1, "Strip Equivalent").Replace("Strip\\Strip.01", "Strip");
			const string ledWiz = "<OutputControllers><LedWiz><Number>1</Number></LedWiz></OutputControllers>";
			const string schedule = "<ScheduledSettings><ScheduledSetting><Name>Night</Name></ScheduledSetting></ScheduledSettings>";
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 01", 1, 32) + custom + "</Toys>" + schedule), Is.Empty);
			Assert.That(HandedOver(ledWiz + schedule), Is.Empty, "also a board whose equivalent DOF adds itself");
			// nor one whose equivalent another toy's output is named after
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 01", 1, 32) + custom.Replace("<OutputName>Strip<", "<OutputName>LedWiz 01 Equivalent<") + "</Toys>"), Is.Empty);
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 01", 1, 32) + custom + "</Toys>"), Is.EqualTo(new[] { "LedWiz 01" }));
			Assert.That(HandedOver(ledWiz + "<Toys>" + OwnEquivalent("LedWiz 01", 1, 32) + "<LedStrip><Name>Strip</Name><OutputControllerName>LedWiz 01 Equivalent</OutputControllerName></LedStrip></Toys>"),
				Is.EqualTo(new[] { "LedWiz 01" }), "a controller of that name is no output");
			Assert.That(HandedOver(ledWiz + "<Toys>" + strip + OwnEquivalent("LedWiz 01", 1, 32) + custom + "</Toys>"), Is.EqualTo(new[] { "LedWiz 01" }), "without a schedule, which libdof reads only from the file");

			// a file that declares a prefix for its own namespace, which saved again may put it on an element libdof then
			// doesn't find
			var prefixed = Path.Combine(_dir, "prefixed.xml");
			File.WriteAllText(prefixed, "<?xml version=\"1.0\"?>\r\n<Cabinet xmlns=\"urn:c\"><Name>Test</Name>" + ledWiz
				+ "<Toys>" + custom.Replace("<LedWizEquivalent>", "<LedWizEquivalent xmlns:p=\"urn:c\">") + "</Toys></Cabinet>\r\n");
			Assert.That(DofImporter.PlanLeavingBoardsToDof(prefixed).Boards, Is.Empty);
			File.WriteAllText(prefixed, "<?xml version=\"1.0\"?>\r\n<Cabinet xmlns=\"urn:c\"><Name>Test</Name>" + ledWiz + "<Toys>" + custom + "</Toys></Cabinet>\r\n");
			Assert.That(DofImporter.PlanLeavingBoardsToDof(prefixed).Boards, Is.EqualTo(new[] { "LedWiz 01" }), "a namespace alone saves as it is");
			// nor writes such a file again for serial ports
			var pinControl = "<?xml version=\"1.0\"?>\r\n<Cabinet xmlns=\"urn:c\"><Name>Test</Name><OutputControllers><PinControl><Name>PinControl</Name><ComPort>COM3</ComPort></PinControl></OutputControllers>"
				+ "<Toys>" + custom.Replace("<LedWizEquivalent>", "<LedWizEquivalent xmlns:p=\"urn:c\">") + "</Toys></Cabinet>\r\n";
			var report = _importer.Import(Folder("ports", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", pinControl)), DofImportMode.Replace,
				new Dictionary<string, string> { ["PinControl"] = "/dev/ttyACM0" });
			Assert.That(Has(report, DofReportSeverity.Warning, "Your serial ports were not applied"), Is.True, report.ToString());
			Assert.That(File.ReadAllText(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")), Does.Not.Contain("p:LedWizEquivalent"));

			// a board libdof rejects takes no name from one it loads
			var rejected = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Name>Left</Name><Number>1</Number><MinCommandIntervalMs>2</MinCommandIntervalMs></LedWiz><LedWiz><Name>Left</Name><Number>17</Number></LedWiz></OutputControllers></Cabinet>\r\n";
			report = Accepted(_importer.Import(Folder("rejected", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", rejected)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "Cabinet.xml names Left without connecting it to directoutputconfig.ini"), Is.True, report.ToString());
		}

		[Test]
		public void SaysWhichBoardsLeavingTheOthersToDofConnects()
		{
			// unit 1's equivalent takes the name unit 2's would get, so only once unit 1 is left to DOF is unit 2, which a
			// setting of its own keeps in the file, connected
			var cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Number>1</Number></LedWiz><LedWiz><Name>Left</Name><Number>2</Number><MinCommandIntervalMs>2</MinCommandIntervalMs></LedWiz></OutputControllers>"
				+ "<Toys>" + OwnEquivalent("LedWiz 01", 1, 32, "Left Equivalent") + "</Toys></Cabinet>\r\n";
			Accepted(_importer.Import(Folder("cabinet", ("directoutputconfig.ini", MainIni), ("directoutputconfig2.ini", SecondIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			var plan = DofImporter.PlanLeavingBoardsToDof(_store.Active);
			Assert.That(plan.Boards, Is.EqualTo(new[] { "LedWiz 01" }));
			Assert.That(plan.ConnectedBoards, Is.EqualTo(new[] { "Left" }));
			Assert.That(plan.ConnectedUnits, Is.EqualTo(new[] { ("LedWiz", 2) }), "as the catalog lists it, for the board's status");
			var report = Accepted(_importer.LeaveBoardsToDof());
			Assert.That(Has(report, DofReportSeverity.Info, "Cabinet.xml names Left without connecting it to directoutputconfig2.ini"), Is.True, report.ToString());
		}

		[Test]
		public void KeepsTheCabinetAGlobalConfigNamesWithOtherFiles()
		{
			// Cabinet*.xml matches the shapes file too, which DOF may take first: the import says so, as it did before
			var global = WindowsGlobalConfig.Replace("C:\\DirectOutput\\Config\\cabinet.xml", "C:\\DirectOutput\\Config\\Cabinet*.xml");
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Old</Name><OutputControllers><LedWiz><Number>1</Number></LedWiz></OutputControllers></Cabinet>\r\n";
			var report = _importer.Import(Folder("old", ("GlobalConfig_B2SServer.xml", global), ("directoutputconfig.ini", MainIni),
				("Cabinet.xml", cabinet), ("CabinetShapes.xml", Shapes)), DofImportMode.Replace);
			Assert.That(Has(report, DofReportSeverity.Error, "matches several files of the configuration"), Is.True, report.ToString());

			// a second pattern that names another file goes with the first one, so the cabinet stays
			var two = WindowsGlobalConfig.Replace("<IniFilesPath>", "<CabinetConfigFilePattern>C:\\DirectOutput\\Config\\Other.xml</CabinetConfigFilePattern><IniFilesPath>");
			report = Accepted(_importer.Import(Folder("two", ("GlobalConfig_B2SServer.xml", two), ("directoutputconfig.ini", MainIni), ("cabinet.xml", cabinet), ("Other.xml", cabinet)), DofImportMode.Replace));
			Assert.That(DofCatalog.Load(_store.Active).HasCabinet, Is.True, report.ToString());
			// and what the action would do says so too: it keeps the file, so there is nothing to do
			Assert.That(DofImporter.PlanLeavingBoardsToDof(_store.Active).Changes, Is.False);
			Rejected(_importer.LeaveBoardsToDof(), "already sets up every board");
		}

		[Test]
		public void ReadsAnEmptyCDataAsAutoConfigOff()
		{
			Assert.That(DofXml.AutoConfigEnabled(XElement.Parse("<Cabinet><AutoConfigEnabled><![CDATA[]]></AutoConfigEnabled></Cabinet>")), Is.False);
			Assert.That(DofXml.AutoConfigEnabled(XElement.Parse("<Cabinet><AutoConfigEnabled></AutoConfigEnabled></Cabinet>")), Is.True);
			// a non-breaking space is text to tinyxml2, so off
			Assert.That(DofXml.AutoConfigEnabled(XElement.Parse("<Cabinet><AutoConfigEnabled>&#160;</AutoConfigEnabled></Cabinet>")), Is.False);
		}

		[Test]
		public void LeavesACabinetWithWhitespaceReferencesAsItIs()
		{
			// tinyxml2 reads a space written as &#32; as text, which parsed looks like a space written out
			const string ledWiz = "<OutputControllers><LedWiz><Number>1</Number></LedWiz></OutputControllers>";
			Assert.That(HandedOver(ledWiz), Is.EqualTo(new[] { "LedWiz 01" }));
			Assert.That(HandedOver("<AutoConfigEnabled>&#32;<!-- note -->true</AutoConfigEnabled>" + ledWiz), Is.Empty);
			Assert.That(HandedOver("<AutoConfigEnabled>&#x20;</AutoConfigEnabled>" + ledWiz), Is.Empty);
			Assert.That(HandedOver(ledWiz + "<Toys><Shaker><Name>A&#32;B</Name><OutputName>Right.01</OutputName></Shaker></Toys>"), Is.Empty);
			// as a tab in an attribute, which .NET reads as a space
			Assert.That(HandedOver("<OutputControllers><PacDrive Name=\"Left\tBoard\" /></OutputControllers>"), Is.Empty);
			// nor a file whose bytes have other elements than .NET reads, which tinyxml2 then reads differently
			var utf16 = Path.Combine(_dir, "utf16.xml");
			File.WriteAllText(utf16, "<?xml version=\"1.0\" encoding=\"utf-16\"?>\r\n<Cabinet><Name>Test</Name>" + ledWiz + "</Cabinet>\r\n", Encoding.Unicode);
			Assert.That(DofImporter.PlanLeavingBoardsToDof(utf16).Boards, Is.Empty);
			// even where its bytes have as many start tags as its elements
			File.WriteAllText(utf16, "<?xml version=\"1.0\" encoding=\"utf-16\"?>\r\n<Cabinet><Name>Test</Name><OutputControllers><LedWiz><Number x=\"\u0122\">1</Number></LedWiz></OutputControllers></Cabinet>\r\n", Encoding.Unicode);
			Assert.That(DofImporter.PlanLeavingBoardsToDof(utf16).Boards, Is.Empty);
			// nor UTF-16 without a byte order mark, nor another encoding than UTF-8, which tinyxml2 reads
			File.WriteAllBytes(utf16, Encoding.Unicode.GetBytes("<Cabinet><OutputControllers><LedWiz><Number x=\"\u0122\">1</Number></LedWiz></OutputControllers></Cabinet>"));
			Assert.That(DofImporter.PlanLeavingBoardsToDof(utf16).Boards, Is.Empty, "as many start tags as elements, but not UTF-8");
			// nor a line feed and a carriage return, one line break to tinyxml2 and two to .NET
			Assert.That(HandedOver("<OutputControllers><LedWiz><Name>A\n\rB</Name><Number>1</Number></LedWiz></OutputControllers>"
				+ "<Toys><Shaker><Name>Shaker</Name><OutputName>A\nB.01</OutputName></Shaker></Toys>"), Is.Empty);
			Assert.That(HandedOver("<OutputControllers><LedWiz><Name><![CDATA[A\n\rB]]></Name><Number>1</Number></LedWiz></OutputControllers>"
				+ "<Toys><Shaker><Name>Shaker</Name><OutputName>A\nB.01</OutputName></Shaker></Toys>"), Is.Empty, "in CDATA too");
			var other = Path.Combine(_dir, "latin1-cabinet.xml");
			File.WriteAllBytes(other, Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>\r\n<Cabinet><Name>T\u00e9st</Name>" + ledWiz + "</Cabinet>\r\n"));
			Assert.That(DofImporter.PlanLeavingBoardsToDof(other).Boards, Is.Empty);
			// but UTF-8, with letters of any language, and ASCII
			File.WriteAllBytes(other, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<Cabinet><Name>T\u00e9st \u86c7</Name>" + ledWiz + "</Cabinet>\r\n")).ToArray());
			Assert.That(DofImporter.PlanLeavingBoardsToDof(other).Boards, Is.EqualTo(new[] { "LedWiz 01" }));
			File.WriteAllBytes(other, Encoding.ASCII.GetBytes("<?xml version=\"1.0\" encoding=\"us-ascii\"?>\r\n<Cabinet><Name>Test</Name>" + ledWiz + "</Cabinet>\r\n"));
			Assert.That(DofImporter.PlanLeavingBoardsToDof(other).Boards, Is.EqualTo(new[] { "LedWiz 01" }));
			// but not in a comment or CDATA, which neither reads it in
			Assert.That(HandedOver("<!-- write &#32; for a space -->" + ledWiz + "<Toys><Shaker><Name><![CDATA[&#32;]]></Name><OutputName>Right.01</OutputName></Shaker></Toys>"),
				Is.EqualTo(new[] { "LedWiz 01" }));
			// nor writes it again for serial ports, which would make DOF read its white space differently
			const string pinControl = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>&#32;</AutoConfigEnabled>"
				+ "<OutputControllers><PinControl><Name>PinControl</Name><ComPort>COM3</ComPort></PinControl></OutputControllers></Cabinet>\r\n";
			var report = _importer.Import(Folder("ports", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", pinControl)), DofImportMode.Replace,
				new Dictionary<string, string> { ["PinControl"] = "/dev/ttyACM0" });
			Assert.That(Has(report, DofReportSeverity.Warning, "Your serial ports were not applied"), Is.True, report.ToString());
			Assert.That(report.SerialPortsApplied, Is.False);
			Assert.That(File.ReadAllText(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")), Does.Contain("&#32;"));
			Rejected(_importer.ApplySerialOverrides(new Dictionary<string, string> { ["PinControl"] = "/dev/ttyACM0" }), "reads differently");
			// nor are they where no board takes one, and are where one does
			var plain = pinControl.Replace("<AutoConfigEnabled>&#32;</AutoConfigEnabled>", "");
			report = Accepted(_importer.Import(Folder("renamed", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", plain)), DofImportMode.Replace,
				new Dictionary<string, string> { ["Renamed"] = "/dev/ttyACM0" }));
			Assert.That(report.SerialPortsApplied, Is.False);
			report = Accepted(_importer.Import(Folder("named", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", plain)), DofImportMode.Replace,
				new Dictionary<string, string> { ["Renamed"] = "/dev/ttyACM1", ["PinControl"] = "/dev/ttyACM0" }));
			Assert.That(report.SerialPortsApplied, Is.True);
			// nor where another board, of any type, has its name
			Assert.That(ConnectableBoards("<Name>Test</Name><OutputControllers><PinControl><Name>Left</Name><ComPort>COM3</ComPort></PinControl><LedWiz><Name>Left</Name><Number>1</Number></LedWiz></OutputControllers>"), Is.Zero);
			// a LedWiz named with white space only has its default name, another board keeps the space
			Assert.That(DofXml.BoardName(XElement.Parse("<LedWiz><Name><![CDATA[ ]]></Name><Number>1</Number></LedWiz>")), Is.EqualTo("LedWiz 01"));
			Assert.That(DofXml.BoardName(XElement.Parse("<PacLed64 Id=\"1\" Name=\" \" />")), Is.EqualTo(" "));
			Assert.That(DofXml.BoardName(XElement.Parse("<LedWiz><Name>&#160;</Name><Number>1</Number></LedWiz>")), Is.EqualTo("\u00a0"), "white space to C's isspace only");
			Assert.That(DofXml.BoardName(XElement.Parse("<PinOne><Number>1</Number></PinOne>")), Is.EqualTo("PinOne Controller 01"));
			// a controller libdof doesn't know it skips, name and all
			Assert.That(ConnectableBoards("<Name>Test</Name><OutputControllers><Custom><Name>Left</Name></Custom><LedWiz><Name>Left</Name><Number>1</Number></LedWiz></OutputControllers>"), Is.EqualTo(1));
			// nor connects its boards, nor where a board's name has a slash
			Assert.That(ConnectableBoards("<Name>Test</Name><OutputControllers><LedWiz><Name>Left</Name><Number>1</Number></LedWiz></OutputControllers>"), Is.EqualTo(1));
			Assert.That(ConnectableBoards("<Name>Test&#32;</Name><OutputControllers><LedWiz><Name>Left</Name><Number>1</Number></LedWiz></OutputControllers>"), Is.Zero);
			Assert.That(ConnectableBoards("<Name>Test</Name><OutputControllers><LedWiz><Name>Left</Name><Number>1</Number></LedWiz>"
				+ "<PacDrive Name=\"A/B\" /></OutputControllers>"), Is.Zero);
		}

		[Test]
		public void FindsWhitespaceDofReadsDifferentlyInTheMarkupOnly()
		{
			Assert.That(DofXml.HasAmbiguousWhitespace("<Cabinet><Name>A B</Name><X a=\"b c\" /></Cabinet>"), Is.False);
			Assert.That(DofXml.HasAmbiguousWhitespace("<Cabinet><Name>A&#32;B</Name></Cabinet>"), Is.True);
			Assert.That(DofXml.HasAmbiguousWhitespace("<Cabinet><Name>A&#x9;</Name></Cabinet>"), Is.True);
			Assert.That(DofXml.HasAmbiguousWhitespace("<Cabinet><Name>A&#33;&amp;</Name><X a=\"&#32;\" /></Cabinet>"), Is.False, "other references, and one in an attribute, read alike");
			Assert.That(DofXml.HasAmbiguousWhitespace("<Cabinet><X a=\"b\tc\" /></Cabinet>"), Is.True);
			Assert.That(DofXml.HasAmbiguousWhitespace("<Cabinet\n  a='b'><X a=\"b\" /></Cabinet>"), Is.False, "white space between attributes");
			// not in comments, CDATA or processing instructions, nor in text that looks like an attribute
			Assert.That(DofXml.HasAmbiguousWhitespace("<!-- &#32; --><Cabinet><Name><![CDATA[&#32;]]></Name><?pi &#32; ?></Cabinet>"), Is.False);
			Assert.That(DofXml.HasAmbiguousWhitespace("<Cabinet><Name>Build = \"Left\nRight\"</Name></Cabinet>"), Is.False);
			// a processing instruction with a comment opener in it ends with its own end
			Assert.That(DofXml.HasAmbiguousWhitespace("<?note <!-- ?><Cabinet><AutoConfigEnabled>&#32;</AutoConfigEnabled><!-- x --></Cabinet>"), Is.True);
		}

		[Test]
		public void ReadsTheOutputNumbersOfAFileWithAmbiguousWhitespaceCarefully()
		{
			const string cabinet = "<Cabinet><Name>A&#32;</Name><Toys><LedWizEquivalent><Name>A</Name><LedWizNumber>1</LedWizNumber><Outputs><LedWizEquivalentOutput><OutputName>X.01</OutputName>"
				+ "NUMBER</LedWizEquivalentOutput></Outputs></LedWizEquivalent></Toys></Cabinet>";
			int[] Devices(string number)
			{
				var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".xml");
				File.WriteAllText(path, cabinet.Replace("NUMBER", number));
				return DofCatalog.CabinetDevices(DofXml.Load(path)).ToArray();
			}
			Assert.That(Devices("<LedWizEquivalentOutputNumber>1</LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }));
			Assert.That(Devices("<LedWizEquivalentOutputNumber />"), Is.EqualTo(new[] { 1 }), "written empty, it has no text");
			Assert.That(Devices("<LedWizEquivalentOutputNumber>&#32;<!-- note -->1</LedWizEquivalentOutputNumber>"), Is.Empty, "libdof reads the space");
			Assert.That(Devices("<LedWizEquivalentOutputNumber>&#32;<![CDATA[1]]></LedWizEquivalentOutputNumber>"), Is.Empty, "before CDATA too");
			Assert.That(Devices("<LedWizEquivalentOutputNumber>1<!-- note --></LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }), "a space before text is part of it");
			Assert.That(Devices("<LedWizEquivalentOutputNumber>&#32;1</LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }), "std::stoi skips it");
			Assert.That(Devices("<LedWizEquivalentOutputNumber>&#32;</LedWizEquivalentOutputNumber>"), Is.Empty, "libdof reads a space alone too");
			Assert.That(Devices("<LedWizEquivalentOutputNumber></LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }), "nothing is no number");
			Assert.That(Devices("<LedWizEquivalentOutputNumber><![CDATA[1]]>&#32;</LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }), "the CDATA comes first");
			Assert.That(Devices("<LedWizEquivalentOutputNumber><!-- note --><![CDATA[1]]></LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }));
			Assert.That(Devices("<LedWizEquivalentOutputNumber><!-- note -->&#32;<![CDATA[1]]></LedWizEquivalentOutputNumber>"), Is.Empty, "after a comment too");
			Assert.That(Devices("<LedWizEquivalentOutputNumber> <![CDATA[1]]></LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }), "a space written out is skipped");
			Assert.That(Devices("<LedWizEquivalentOutputNumber>\r\n\t<!-- a -->\r\n\t&#x20;\r\n<!-- b -->1</LedWizEquivalentOutputNumber>"), Is.Empty, "over lines");
			Assert.That(Devices("<LedWizEquivalentOutputNumber a=\"&#32;>\">1</LedWizEquivalentOutputNumber>"), Is.EqualTo(new[] { 1 }), "an attribute is no text");

			// found where it is with letters of more than one byte before it, in UTF-8 as tinyxml2 reads it
			var utf8 = Path.Combine(_dir, "utf8.xml");
			string Utf8(string number) => "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n"
				+ cabinet.Replace("<Name>A&#32;</Name>", "<Name>A&#32;\u00e9\u86c7</Name><!-- \u00e9\u00e9 -->").Replace("NUMBER", number);
			File.WriteAllText(utf8, Utf8("<LedWizEquivalentOutputNumber><!-- \u00e9 --> <![CDATA[1]]></LedWizEquivalentOutputNumber>"), new UTF8Encoding(true));
			Assert.That(DofCatalog.CabinetDevices(DofXml.Load(utf8)), Is.EqualTo(new[] { 1 }));
			File.WriteAllText(utf8, Utf8("<LedWizEquivalentOutputNumber><!-- \u00e9 -->&#32;<![CDATA[1]]></LedWizEquivalentOutputNumber>"), new UTF8Encoding(false));
			Assert.That(DofCatalog.CabinetDevices(DofXml.Load(utf8)), Is.Empty);
			// a file VPE reads differently, which it doesn't change, rather warns
			File.WriteAllBytes(utf8, Encoding.Latin1.GetBytes(Utf8("<LedWizEquivalentOutputNumber><!-- note -->&#32;<![CDATA[1]]></LedWizEquivalentOutputNumber>").Replace("UTF-8", "ISO-8859-1")));
			Assert.That(DofCatalog.CabinetDevices(DofXml.Load(utf8)), Is.Empty);
		}

		// How many boards of a cabinet file VPE would connect to their ini files.
		private int ConnectableBoards(string cabinet)
		{
			var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".xml");
			File.WriteAllText(path, "<?xml version=\"1.0\"?>\r\n<Cabinet>" + cabinet + "</Cabinet>\r\n");
			var xml = DofXml.Load(path);
			return DofCatalog.CabinetControllers(xml).Count(c => DofImporter.Connectable(c, xml.Root));
		}

		[Test]
		public void ReadsTheDevicesOfEquivalentsAsLibdof()
		{
			var cabinet = XDocument.Parse("<Cabinet><Toys><LedWizEquivalent><Name>A</Name><LedWizNumber>1<!-- note -->old</LedWizNumber></LedWizEquivalent>"
				+ "<LedWizEquivalent><Name>B</Name><LedWizNumber> 3x</LedWizNumber></LedWizEquivalent>"
				// libdof drops one with an output number std::stoi doesn't read
				+ "<LedWizEquivalent><Name>C</Name><LedWizNumber>4</LedWizNumber><Outputs><LedWizEquivalentOutput><OutputName>X.01</OutputName>"
				+ "<LedWizEquivalentOutputNumber>bad</LedWizEquivalentOutputNumber></LedWizEquivalentOutput></Outputs></LedWizEquivalent></Toys></Cabinet>");
			Assert.That(DofCatalog.CabinetDevices(cabinet), Is.EqualTo(new[] { 1, 3 }));

			// a number without text is none, unless the file may write it as a space libdof reads
			const string blank = "<Cabinet><Toys><LedWizEquivalent><Name>A</Name><LedWizNumber>1</LedWizNumber><Outputs><LedWizEquivalentOutput><OutputName>X.01</OutputName>"
				+ "<LedWizEquivalentOutputNumber>NUMBER</LedWizEquivalentOutputNumber></LedWizEquivalentOutput></Outputs></LedWizEquivalent></Toys></Cabinet>";
			var path = Path.Combine(_dir, "blank.xml");
			File.WriteAllText(path, blank.Replace("NUMBER", " "));
			Assert.That(DofCatalog.CabinetDevices(DofXml.Load(path)), Is.EqualTo(new[] { 1 }));
			File.WriteAllText(path, blank.Replace("NUMBER", "&#32;"));
			Assert.That(DofCatalog.CabinetDevices(DofXml.Load(path)), Is.Empty);
		}

		[Test]
		public void LeavesTheBoardsOfTheConfigurationAskedAboutOnly()
		{
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Old</Name><AutoConfigEnabled>false</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Number>1</Number></LedWiz></OutputControllers></Cabinet>\r\n";
			Accepted(_importer.Import(Folder("old", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			var asked = _store.Active.Id;
			// another one became active since
			Accepted(_importer.Import(Folder("newer", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			Rejected(_importer.LeaveBoardsToDof(asked), "changed meanwhile");
			Assert.That(DofCatalog.Load(_store.Active).HasCabinet, Is.True);
			Accepted(_importer.LeaveBoardsToDof(_store.Active.Id));
		}

		[Test]
		public void KeepsTheCommentsOfAChangedCabinet()
		{
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Old</Name><OutputControllers><LedWiz><Number>1</Number></LedWiz>"
				+ "<TeensyStripController><!-- the strip behind the backbox --><Name>Teensy</Name><ComPortName>COM5</ComPortName></TeensyStripController>"
				+ "</OutputControllers></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("old", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "DOF sets up LedWiz 01 itself when it finds it"), Is.True, report.ToString());
			Assert.That(File.ReadAllText(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")), Does.Contain("<!-- the strip behind the backbox -->"));
		}

		[Test]
		public void LeavesTheBoardsDofSetsUpItselfToDof()
		{
			var report = Accepted(_importer.Import(Folder("old", ("directoutputconfig.ini", MainIni), ("directoutputconfig3.ini", SecondIni),
				("directoutputconfig30.ini", SecondIni), ("Cabinet.xml", OldSetup)), DofImportMode.Replace));
			foreach (var board in new[] { "Left", "LedWiz 02", "Pinscape Controller 01" }) {
				Assert.That(Has(report, DofReportSeverity.Info, $"DOF sets up {board} itself when it finds it, so Cabinet.xml no longer names it."), Is.True, report.ToString());
			}
			// LedWiz 3 keeps its setting, and VPE connects it as DOF would
			Assert.That(Has(report, DofReportSeverity.Info, "Cabinet.xml names LedWiz 03 without connecting it to directoutputconfig3.ini"), Is.True, report.ToString());
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.HasCabinet, Is.True);
			Assert.That(catalog.Controllers.Select(c => c.Name), Is.EqualTo(new[] { "LedWiz", "PacDrive", "Teensy" }));
			Assert.That(catalog.EquivalentDevices, Is.EqualTo(new[] { 3, 30 }), "DOF's own equivalent for LedWiz 2 went with it");
			Assert.That(catalog.Controllers.Single(c => c.Type == "PacDrive").UsedByToys, Is.True);
			Assert.That(catalog.Controllers.Any(c => c.LeftToDof), Is.False, "nothing more to leave to DOF");
			Assert.That(catalog.Controllers.Any(c => c.Connectable), Is.False, "nor to connect");
			Assert.That(DofImporter.PlanLeavingBoardsToDof(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")).Changes, Is.False);

			// a zip merged in keeps the cabinet as it is
			report = Accepted(_importer.Import(Zip("again.zip", ("directoutputconfig.ini", MainIni))));
			Assert.That(report.ToString(), Does.Not.Contain("no longer names"));
		}

		[Test]
		public void KeepsNoCabinetWhenDofSetsUpAllTheBoards()
		{
			const string cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Old</Name><AutoConfigEnabled>True</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Number>1</Number></LedWiz><PacLed64 Id=\"1\" Name=\"Pac\" /></OutputControllers><Toys /><CurveList /></Cabinet>\r\n";
			var report = Accepted(_importer.Import(Folder("old", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("directoutputconfig.ini", MainIni),
				("cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Info, "DOF sets up all your boards itself, so the configuration keeps no cabinet.xml."), Is.True, report.ToString());
			Assert.That(report.Entries.Any(e => e.Severity == DofReportSeverity.Warning), Is.False, report.ToString());
			var revision = _store.Active;
			Assert.That(DofCatalog.Load(revision).HasCabinet, Is.False);
			Assert.That(File.Exists(Path.Combine(revision.ConfigDir, "cabinet.xml")), Is.False);
			Assert.That(XDocument.Load(revision.GlobalConfigFile).Root.Element("CabinetConfigFilePattern").Value, Is.Empty);
			// the global config kept for the next import names none either, so a merge says nothing about it
			Assert.That(XDocument.Load(Path.Combine(revision.BasePath, DofRevision.SourceFolder, "GlobalConfig_B2SServer.xml")).Root.Element("CabinetConfigFilePattern"), Is.Null);
			Assert.That(XDocument.Load(Path.Combine(revision.BasePath, DofRevision.SourceFolder, "GlobalConfig_B2SServer.xml")).Root.Element("LedWizDefaultMinCommandIntervalMs"), Is.Not.Null);
			report = Accepted(_importer.Import(Zip("again.zip", ("directoutputconfig.ini", MainIni))));
			Assert.That(report.ToString(), Does.Not.Contain("cabinet.xml"));
		}

		[Test]
		public void LeavesTheBoardsOfTheActiveConfigurationToDof()
		{
			// a cabinet that turns DOF's own setup off keeps its boards on import
			var off = OldSetup.Replace("<Name>Old</Name>", "<Name>Old</Name><AutoConfigEnabled>false</AutoConfigEnabled>");
			var report = Accepted(_importer.Import(Folder("old", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", off)), DofImportMode.Replace));
			Assert.That(report.ToString(), Does.Not.Contain("no longer names"));
			var cabinetFile = Path.Combine(_store.Active.ConfigDir, "Cabinet.xml");
			var plan = DofImporter.PlanLeavingBoardsToDof(cabinetFile);
			Assert.That((plan.Changes, plan.TurnsOnAutoConfig, plan.RemovesCabinet), Is.EqualTo((true, true, false)));
			Assert.That(plan.Boards, Is.EqualTo(new[] { "Left", "LedWiz 02", "Pinscape Controller 01" }));
			Assert.That(plan.KeptBoards, Is.EqualTo(new[] { "LedWiz 03", "PacDrive", "Teensy" }));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.Controllers.Where(c => c.LeftToDof).Select(c => c.Name), Is.EqualTo(new[] { "Left", "LedWiz", "Pinscape" }), "LedWiz 2 by DOF's own equivalent");
			Assert.That(catalog.CabinetFile, Is.EqualTo("Cabinet.xml"));

			// asked, they go, and DOF's own setup is on
			var before = _store.Active.Id;
			report = Accepted(_importer.LeaveBoardsToDof());
			Assert.That(_store.Active.Id, Is.Not.EqualTo(before));
			Assert.That(Has(report, DofReportSeverity.Info, "DOF sets up the boards it finds itself again, which Cabinet.xml had turned off."), Is.True, report.ToString());
			var root = XDocument.Load(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")).Root;
			Assert.That(root.Element("AutoConfigEnabled"), Is.Null);
			Assert.That(root.Element("OutputControllers").Elements().Select(DofXml.BoardName), Is.EqualTo(new[] { "LedWiz 03", "PacDrive", "Teensy" }));
			Rejected(_importer.LeaveBoardsToDof(), "DOF already sets up every board it can itself; the others need Cabinet.xml.");

			// with nothing left that only a cabinet file sets up, the configuration keeps none
			const string ledWizOnly = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Old</Name><AutoConfigEnabled>0</AutoConfigEnabled><OutputControllers>"
				+ "<LedWiz><Number>1</Number></LedWiz></OutputControllers></Cabinet>\r\n";
			Accepted(_importer.Import(Folder("wiz", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", ledWizOnly)), DofImportMode.Replace));
			Assert.That(DofImporter.PlanLeavingBoardsToDof(Path.Combine(_store.Active.ConfigDir, "Cabinet.xml")).RemovesCabinet, Is.True);
			report = Accepted(_importer.LeaveBoardsToDof());
			Assert.That(Has(report, DofReportSeverity.Info, "the configuration keeps no Cabinet.xml"), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).HasCabinet, Is.False);
			Rejected(_importer.LeaveBoardsToDof(), "DOF already sets up all your boards itself.");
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
		public void ReadsTheEquivalentsNumbersAsLibdofDoes()
		{
			// std::stoi reads 30 from 30old, for the device and its strip's ports alike
			var cabinet = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Cabinet><Name>Test</Name><OutputControllers /><Toys>"
				+ "<LedStrip><Name>Undercab</Name><Width>1</Width><Height>60</Height></LedStrip>"
				+ "<LedWizEquivalent><Name>LedWizEquivalent 30</Name><LedWizNumber>30old</LedWizNumber><Outputs>"
				+ "<LedWizEquivalentOutput><OutputName>Undercab</OutputName><LedWizEquivalentOutputNumber>4</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>"
				+ "</Outputs></LedWizEquivalent></Toys></Cabinet>\r\n";
			Accepted(_importer.Import(Folder("Strip", ("Config/cabinet.xml", cabinet), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			var device = DofCatalog.Load(_store.Active).Devices.Single();
			Assert.That(device.RgbPorts, Is.EqualTo(new[] { 4 }));
			Assert.That(device.Ports[3], Is.EqualTo("Undercab"));
			// the cabinet's toys by type and name, which a report leaves out
			Assert.That(DofCatalog.Load(_store.Active).CabinetToys, Is.EqualTo(new[] { new DofToy("LedStrip", "Undercab"), new DofToy("LedWizEquivalent", "LedWizEquivalent 30") }));

			// the first output of a number is the one libdof drives, also where another reads as the same number
			var twice = cabinet.Replace("</LedStrip>", "</LedStrip><LedStrip><Name>Other</Name><Width>2</Width><Height>8</Height></LedStrip>")
				.Replace("</Outputs>", "<LedWizEquivalentOutput><OutputName>Other</OutputName><LedWizEquivalentOutputNumber>4old</LedWizEquivalentOutputNumber></LedWizEquivalentOutput></Outputs>");
			Accepted(_importer.Import(Folder("Twice", ("Config/cabinet.xml", twice), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			Assert.That(DofCatalog.Load(_store.Active).Devices.Single().Ports[3], Is.EqualTo("Undercab"));
			// also where the first output of the number is no strip's
			var board = cabinet.Replace("<Outputs>", "<Outputs><LedWizEquivalentOutput><OutputName>LedWiz 01.01</OutputName><LedWizEquivalentOutputNumber>4</LedWizEquivalentOutputNumber></LedWizEquivalentOutput>");
			Accepted(_importer.Import(Folder("Board", ("Config/cabinet.xml", board), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			Assert.That(DofCatalog.Load(_store.Active).Devices.Single().RgbPorts, Is.Empty);
			// and the name of that first output as libdof reads it, up to a comment
			var comment = cabinet.Replace("<OutputName>Undercab<", "<OutputName>Undercab<!-- note -->old<")
				.Replace("</Outputs>", "<LedWizEquivalentOutput><OutputName>Other</OutputName><LedWizEquivalentOutputNumber>4</LedWizEquivalentOutputNumber></LedWizEquivalentOutput></Outputs>");
			Accepted(_importer.Import(Folder("Comment", ("Config/cabinet.xml", comment), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			Assert.That(DofCatalog.Load(_store.Active).Devices.Single().RgbPorts, Is.EqualTo(new[] { 4 }));
			// a strip's own name read the same way
			var named = comment.Replace("<LedStrip><Name>Undercab</Name>", "<LedStrip><Name>Undercab<!-- note -->x</Name>");
			Accepted(_importer.Import(Folder("Named", ("Config/cabinet.xml", named), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			Assert.That(DofCatalog.Load(_store.Active).Devices.Single().RgbPorts, Is.EqualTo(new[] { 4 }));
			// compared as written: a strip whose name only reads the same once trimmed is another one
			var spaced = cabinet.Replace("<LedStrip><Name>Undercab</Name><Width>1</Width>", "<LedStrip><Name>Undercab <!-- note -->x</Name><Width>3</Width><Height>3</Height></LedStrip><LedStrip><Name>Undercab</Name><Width>1</Width>");
			Accepted(_importer.Import(Folder("Spaced", ("Config/cabinet.xml", spaced), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			Assert.That(DofCatalog.Load(_store.Active).CabinetStrips.Values.Single().Width, Is.EqualTo(1));
			// and only the first equivalent of a device maps it, even one without outputs
			var first = cabinet.Replace("<LedWizEquivalent>", "<LedWizEquivalent><Name>First</Name><LedWizNumber>30</LedWizNumber><Outputs /></LedWizEquivalent><LedWizEquivalent>");
			Accepted(_importer.Import(Folder("First", ("Config/cabinet.xml", first), ("Config/directoutputconfig30.ini", Header + "#\"Rom\",\"Knocker\"\r\nrom,S1,0,0,0,0,0\r\n"))));
			Assert.That(DofCatalog.Load(_store.Active).Devices.Single().RgbPorts, Is.Empty);

			// a space written as a reference before the number is none to std::stoi, so libdof drops the equivalent
			var path = Path.Combine(_dir, "space.xml");
			File.WriteAllText(path, cabinet.Replace("<LedWizNumber>30old<", "<LedWizNumber>&#32;<!-- note -->30old<"));
			Assert.That(DofCatalog.CabinetDevices(DofXml.Load(path)), Is.Empty);
		}

		[Test]
		public void FindsTheBoardAnOutputIsOnAsLibdofDoes()
		{
			var boards = new[] { "Outer", "Left", "My.Board" };
			// a board in front only says where to look
			Assert.That(DofXml.OutputBoard("Outer/Left.01", boards), Is.EqualTo("Left"));
			Assert.That(DofXml.OutputBoard("Left\\Left.01", boards), Is.EqualTo("Left"));
			Assert.That(DofXml.OutputBoard("Left.01", boards), Is.EqualTo("Left"));
			Assert.That(DofXml.OutputBoard("Left//Left.01", boards), Is.EqualTo("Left"), "libdof drops empty parts");
			Assert.That(DofXml.OutputBoard("My.Board.05", boards), Is.EqualTo("My.Board"), "by its outputs' names");
			Assert.That(DofXml.OutputBoard("Nope/Left.01", boards), Is.Null, "nothing where the board in front isn't one");
			Assert.That(DofXml.OutputBoard("Left.x", boards), Is.Null);

			// so the catalog says which board a toy uses
			var cabinet = "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><OutputControllers><LedWiz><Name>Outer</Name><Number>1</Number></LedWiz>"
				+ "<LedWiz><Name>Left</Name><Number>2</Number></LedWiz></OutputControllers>"
				+ "<Toys><Shaker><Name>Shaker</Name><OutputName>Outer/Left.01</OutputName></Shaker></Toys></Cabinet>\r\n";
			Accepted(_importer.Import(Folder("outer", ("directoutputconfig.ini", MainIni), ("Cabinet.xml", cabinet)), DofImportMode.Replace));
			var used = DofCatalog.Load(_store.Active).Controllers.ToDictionary(c => c.Name, c => c.UsedByToys);
			Assert.That(used, Is.EqualTo(new Dictionary<string, bool> { ["Outer"] = false, ["Left"] = true }));
		}

		[Test]
		public void ReadsAutoConfigOffWhereItsTextStartsWithAReferencedSpace()
		{
			var path = Path.Combine(_dir, "auto.xml");
			File.WriteAllText(path, "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled>&#32;</AutoConfigEnabled></Cabinet>\r\n");
			Assert.That(DofXml.AutoConfigEnabled(DofXml.Load(path).Root), Is.False, "a space to tinyxml2, which isn't true");
			File.WriteAllText(path, "<?xml version=\"1.0\"?>\r\n<Cabinet><Name>Test</Name><AutoConfigEnabled> </AutoConfigEnabled></Cabinet>\r\n");
			Assert.That(DofXml.AutoConfigEnabled(DofXml.Load(path).Root), Is.True, "white space written out is no text");
			// where VPE reads the file differently and can't tell, by what it reads
			File.WriteAllBytes(path, Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>\r\n<Cabinet><Name>T\u00e9st</Name>"
				+ "<AutoConfigEnabled xml:space=\"preserve\"> <![CDATA[true]]></AutoConfigEnabled></Cabinet>\r\n"));
			Assert.That(DofXml.AutoConfigEnabled(DofXml.Load(path).Root), Is.True);
		}

		[Test]
		public void SaysNoSerialPortsWereAppliedWhereNothingWasPublished()
		{
			var report = new DofImportReport { SerialPortsApplied = true };
			Assert.That(report.SerialPortsApplied, Is.False);
			report.Revision = "r";
			Assert.That(report.SerialPortsApplied, Is.True);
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
			Assert.That(Has(report, DofReportSeverity.Warning, "Shaker"), Is.True, "toys libdof skips are named");
			Assert.That(Has(report, DofReportSeverity.Warning, "RGBAToy"), Is.False, "libdof loads RGBAToy from cabinet.xml");
			Assert.That(Has(report, DofReportSeverity.Warning, "AnalogAlphaToy"), Is.False, "libdof loads AnalogAlphaToy from cabinet.xml");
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
			Rejected(_importer.ApplySerialOverrides(new Dictionary<string, string> { ["Nope"] = "/dev/ttyACM1" }), "sets up no board named");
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
			Assert.That(Has(report, DofReportSeverity.Warning, "sets up no board named \"Nope\""), Is.True, report.ToString());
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
		public void ACabinetTheGlobalConfigNamesIsImportedOrLeftToDof()
		{
			// As DOF does without the file: DOF's installer names one whether there is one or not.
			var report = Accepted(_importer.Import(Folder("none", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("directoutputconfig.ini", MainIni))));
			Assert.That(Has(report, DofReportSeverity.Info, "The global config names cabinet.xml for your boards, which the configuration doesn't have, so DOF sets up the boards it finds itself."), Is.True, report.ToString());
			Assert.That(report.Entries.Any(e => e.Severity == DofReportSeverity.Warning), Is.False, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).HasCabinet, Is.False);
			Assert.That(XDocument.Load(_store.Active.GlobalConfigFile).Root.Element("CabinetConfigFilePattern").Value, Is.Empty);
			_store.Clear(_store.Active.Id);
			// But another file that sets up boards doesn't go unnoticed: it is not the one named.
			var other = Cabinet.Replace("<Name>Test</Name>", "<Name>Other</Name>");
			Rejected(_importer.Import(Folder("other", ("GlobalConfig_B2SServer.xml", WindowsGlobalConfig), ("Other.xml", other), ("directoutputconfig.ini", MainIni))),
				"The global config names cabinet.xml for your boards, which the configuration doesn't have. Import cabinet.xml too.");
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
			Rejected(_importer.Import(Folder("two", ("GlobalConfig_B2SServer.xml", pattern), ("Cabinet-Home.xml", Cabinet), ("Cabinet-Club.xml", other), ("directoutputconfig.ini", MainIni))), "several files that set up boards");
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
			Assert.That(Has(report, DofReportSeverity.Warning, "cabinet.xml of the previous one"), Is.True, report.ToString());
		}

		[Test]
		public void AFolderWithOnlyTheCabinetSaysToImportTheFile()
		{
			var cabinetOnly = Folder("Config", ("cabinet.xml", Cabinet), ("Examples/directoutputconfig.ini", MainIni));
			// nothing active yet: only the reason
			var report = Rejected(_importer.Import(cabinetOnly, DofImportMode.Replace), "has no DOF ini file");
			Assert.That(report.RejectionReason, Does.Not.Contain("To add cabinet.xml"));
			Accepted(_importer.Import(Zip("config.zip", ("directoutputconfig.ini", MainIni))));
			report = Rejected(_importer.Import(cabinetOnly, DofImportMode.Replace), "To add cabinet.xml to the active configuration, import it alone instead of the folder");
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
			Assert.That(Has(report, DofReportSeverity.Warning, DofCatalog.CabinetDeviceWithoutIni(1, false, "cabinet.xml")), Is.True, report.ToString());
			Assert.That(Has(report, DofReportSeverity.Warning, DofCatalog.CabinetDeviceWithoutIni(30, false, "cabinet.xml")), Is.True, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).CabinetDevicesWithoutIni, Is.EqualTo(new[] { 1, 30 }));

			// a legacy ledcontrol.ini is device 1
			report = Accepted(_importer.Import(Folder("Legacy", ("ledcontrol.ini", MainIni), ("cabinet.xml", Cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, "but no ini file is device"), Is.False, report.ToString());
			Assert.That(DofCatalog.Load(_store.Active).CabinetDevicesWithoutIni, Is.Empty);
			// and next to ledcontrol files the missing device is named as one: a directoutputconfig file would hide them all
			report = Accepted(_importer.Import(Folder("Legacy30", ("ledcontrol.ini", MainIni), ("cabinet.xml", cabinet)), DofImportMode.Replace));
			Assert.That(Has(report, DofReportSeverity.Warning, DofCatalog.CabinetDeviceWithoutIni(30, true, "cabinet.xml")), Is.True, report.ToString());
			Assert.That(DofCatalog.CabinetDeviceWithoutIni(30, true, "cabinet.xml"), Does.Contain("(ledcontrol30.ini)"));
			var catalog = DofCatalog.Load(_store.Active);
			Assert.That(catalog.LegacyInis, Is.True);
			Assert.That(catalog.CabinetDevicesWithoutIni, Is.EqualTo(new[] { 30 }));
		}
	}
}
