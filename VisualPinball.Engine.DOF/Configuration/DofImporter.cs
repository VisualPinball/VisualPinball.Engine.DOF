// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;

namespace VisualPinball.Engine.DOF.Configuration
{
	public enum DofImportMode
	{
		/// <summary>
		/// Files of the import replace those of the active configuration, the rest is kept: a Config Tool zip (ini files,
		/// table mappings, shapes) keeps the cabinet and global config imported before. All ini files are replaced
		/// together, so a device the new set no longer has disappears.
		/// </summary>
		Merge,
		/// <summary>The import is the whole configuration.</summary>
		Replace,
	}

	/// <summary>Bounds that keep a hostile or mistaken import from filling the disk or walking a whole drive.</summary>
	public sealed class DofImportLimits
	{
		/// <summary>Largest single file, in bytes.</summary>
		public long MaxFileBytes { get; set; } = 64L * 1024 * 1024;
		/// <summary>Largest sum of the imported files, in bytes.</summary>
		public long MaxTotalBytes { get; set; } = 512L * 1024 * 1024;
		/// <summary>Most entries of a zip, or files of a folder, looked at.</summary>
		public int MaxEntries { get; set; } = 5000;
		/// <summary>Deepest folder nesting inside a zip or folder.</summary>
		public int MaxDepth { get; set; } = 8;
	}

	/// <summary>
	/// Imports a DOF configuration (a Config Tool zip, a <c>directoutputconfig</c> folder of DOF or VPX, or a single
	/// file) into a new revision of a <see cref="DofConfigStore"/>, and makes it active if it is valid.
	/// </summary>
	/// <remarks>
	/// The import is staged and checked before anything changes: only DOF file types are taken, entries with absolute
	/// paths or <c>..</c> are rejected, sizes are bounded, every ini and XML file must parse (XML without DTDs). The
	/// revision gets a generated global config whose file patterns point into it (see <see cref="DofGlobalConfig"/>),
	/// and libdof reads its ini files and its cabinet's output controllers once before it is activated: a controller
	/// libdof would skip at the start of a session, such as a PacUIO without an Id, is reported with libdof's reason. A
	/// rejected import leaves the active configuration as it was.
	/// </remarks>
	public sealed class DofImporter
	{
		private static readonly string[] ImageExtensions = { ".png", ".gif", ".jpg", ".jpeg", ".bmp" };

		private static readonly HashSet<string> SupportedControllers = new HashSet<string>(StringComparer.Ordinal) {
			"ArtNet", "DudesCab", "FT245RBitbangController", "LedWiz", "NullOutputController", "PacDrive", "PacLed64", "PacUIO",
			"PinControl", "PinOne", "Pinscape", "PinscapePico", "TeensyStripController", "UMXController", "WemosD1MPStripController",
		};
		private static readonly HashSet<string> StubbedControllers = new HashSet<string>(StringComparer.Ordinal) {
			"WS2811StripController", "DirectStripController",
		};
		private static readonly HashSet<string> SupportedToys = new HashSet<string>(StringComparer.Ordinal) {
			"LedWizEquivalent", "LedStrip", "AnalogAlphaToy", "RGBAToy",
		};

		private readonly DofConfigStore _store;

		public DofImportLimits Limits { get; } = new DofImportLimits();

		/// <summary>Whether port names are checked as on Windows; the current platform unless a test says otherwise.</summary>
		internal bool WindowsPortNames { get; set; } = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);

		/// <summary>Checks the revision with libdof before activating it. Tests that run without the native library turn it off.</summary>
		public bool ValidateWithLibdof { get; set; } = true;

		public DofImporter(DofConfigStore store)
		{
			_store = store ?? throw new ArgumentNullException(nameof(store));
		}

		/// <summary>Imports a zip file, a folder or a single configuration file.</summary>
		public DofImportReport Import(string source, DofImportMode mode = DofImportMode.Merge) => Import(source, mode, null);

		/// <summary>Imports a zip file, a folder or a single configuration file, with the serial ports of your controllers.</summary>
		/// <param name="source">The zip, folder or file.</param>
		/// <param name="mode">Whether the import replaces the active configuration or is merged into it.</param>
		/// <param name="serialOverrides">
		/// Controller name to serial port, applied to the imported cabinet before it becomes active, so the import is one
		/// revision and undoing it restores the configuration before it. A controller the cabinet doesn't have, or one
		/// without a serial port, is reported and skipped.
		/// </param>
		public DofImportReport Import(string source, DofImportMode mode, IReadOnlyDictionary<string, string> serialOverrides)
			=> Import(source, mode, serialOverrides, null, CancellationToken.None);

		/// <summary>
		/// Imports a Config Tool zip that was downloaded rather than chosen as a file, such as with the cabinet's API key
		/// (see <see cref="DofConfigToolClient"/>). It is merged as a zip the user imports is.
		/// </summary>
		/// <param name="zip">The zip's bytes.</param>
		/// <param name="origin">Where it came from, for the configuration's details, such as <see cref="DofConfigToolClient.Origin"/>.</param>
		/// <param name="serialOverrides">As for <see cref="Import(string, DofImportMode, IReadOnlyDictionary{string, string})"/>.</param>
		/// <param name="cancellation">Stops the import before it becomes the active configuration.</param>
		public DofImportReport ImportDownload(byte[] zip, string origin, IReadOnlyDictionary<string, string> serialOverrides, CancellationToken cancellation = default)
		{
			// a download, named or not: it has to bring ini files
			origin = string.IsNullOrWhiteSpace(origin) ? "the download" : origin;
			if (zip == null || zip.Length == 0) {
				var empty = new DofImportReport { Origin = origin };
				empty.Error("The download is empty.");
				return empty;
			}
			string holder = null;
			try {
				holder = _store.CreateStaging();
				var path = Path.Combine(holder, "directoutputconfig.zip");
				File.WriteAllBytes(path, zip);
				return Import(path, DofImportMode.Merge, serialOverrides, origin, cancellation);
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
				var failed = new DofImportReport { Origin = origin };
				failed.Error($"Keeping the download failed: {e.Message}");
				return failed;
			} finally {
				if (holder != null) {
					DofConfigStore.TryDelete(holder);
				}
			}
		}

		/// <param name="downloadedFrom">Where a downloaded zip came from, which the report names instead of the file it was kept in; null for a file of the user.</param>
		private DofImportReport Import(string source, DofImportMode mode, IReadOnlyDictionary<string, string> serialOverrides, string downloadedFrom,
			CancellationToken cancellation)
		{
			var report = new DofImportReport();
			if (string.IsNullOrEmpty(source) || (!File.Exists(source) && !Directory.Exists(source))) {
				report.Error($"\"{source}\" does not exist.");
				return report;
			}
			var name = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
			// A drive's root has no name of its own: keep the whole path.
			if (name.Length == 0) {
				name = source;
			}
			if (downloadedFrom != null) {
				report.Origin = downloadedFrom;
				report.Info(DofReportTopic.Files, $"Downloaded from {downloadedFrom}.");
			} else {
				report.Origin = Directory.Exists(source) ? $"the folder {name}" : name;
				// the whole path: a report must tell which of two folders of the same name it was
				report.Info(DofReportTopic.Files, $"Imported from {Path.GetFullPath(source)}.");
			}
			var staging = _store.CreateStaging();
			try {
				var input = Path.Combine(staging, "in");
				Directory.CreateDirectory(input);
				if (Directory.Exists(source)) {
					StageFolder(source, input, report);
				} else if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) {
					StageZip(source, input, report);
				} else {
					StageFile(source, input, report);
				}
				if (report.HasErrors) {
					return report;
				}
				report.Info(DofReportTopic.Files, Found(input));
				var imported = Classify(input, report);
				if (report.HasErrors) {
					return report;
				}
				if (downloadedFrom != null && imported.Inis.Count == 0) {
					// a zip of the Config Tool always has them: without, the merge would keep the ones of before and say it imported
					report.Error($"The download from {downloadedFrom} has no DOF ini file (directoutputconfig.ini or directoutputconfigN.ini) to import.");
					return report;
				}
				if (downloadedFrom != null) {
					LeaveOutRouting(imported, downloadedFrom, report);
				}
				// held until Write copied them: an import published meanwhile must not prune the revision the merge keeps files of
				using var lease = _store.AcquireForReading();
				var active = lease?.Revision;
				var config = Merge(imported, mode == DofImportMode.Merge ? active : null, active != null, report);
				if (report.HasErrors) {
					return report;
				}
				// a cabinet file the import brings may be one of an older setup: what DOF sets up itself is left to DOF
				if (config.Cabinet != null && config.Cabinets.Contains(config.Cabinet)) {
					HandOverBoards(config, staging, report, false);
				}
				if (serialOverrides != null && serialOverrides.Count > 0) {
					if (config.Cabinet == null) {
						report.Warning(DofReportTopic.General, "DOF sets up all your boards itself, so no board needs your serial ports and they were not applied.");
					} else {
						SetSerialPorts(config, serialOverrides, staging, report, false);
					}
				}
				ConnectNamedBoards(config, staging, report);
				ResolveShapes(config);
				Analyse(config, WindowsPortNames, report);
				if (report.HasErrors) {
					return report;
				}
				// Write adds it here, once libdof accepted the configuration: a rejected one leaves the previous one in use.
				// Ahead of what validation adds: the import's confirmation shows the first warning.
				var replaced = mode == DofImportMode.Replace && active != null ? Replaced(active, config) : null;
				if (cancellation.IsCancellationRequested) {
					// nobody waits for it any more, such as the settings that were left
					report.Error(Stopped);
					return report;
				}
				Write(config, report, replaced, report.Entries.Count, cancellation: cancellation, retained: lease);
				return report;
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException || e is DofException) {
				report.Error($"Reading the import failed: {e.Message}");
				return report;
			} finally {
				DofConfigStore.TryDelete(staging);
			}
		}

		/// <summary>
		/// Sets the serial port of cabinet controllers, by controller name, in a new revision made from the active one. A
		/// cabinet file written on Windows names ports like COM3, which other platforms call /dev/ttyACM0 and the like.
		/// </summary>
		/// <param name="ports">Controller name to serial port. Controllers not listed keep theirs.</param>
		public DofImportReport ApplySerialOverrides(IReadOnlyDictionary<string, string> ports)
		{
			var report = new DofImportReport();
			// held until Write copied its files, and written over it only
			using var lease = _store.AcquireForReading();
			var active = lease?.Revision;
			if (active == null) {
				report.Error("No DOF configuration is imported.");
				return report;
			}
			report.Origin = "new serial ports";
			var staging = _store.CreateStaging();
			try {
				var config = Read(active);
				if (config.Cabinet == null) {
					report.Error("DOF sets up all your boards itself, so there are no serial ports to set.");
					return report;
				}
				if (!SetSerialPorts(config, ports, staging, report, true)) {
					return report;
				}
				ResolveShapes(config);
				Analyse(config, WindowsPortNames, report);
				if (!report.HasErrors) {
					Write(config, report, retained: lease, expectedActive: active.Id);
				}
				return report;
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is DofException) {
				report.Error($"Writing the configuration failed: {e.Message}");
				return report;
			} finally {
				DofConfigStore.TryDelete(staging);
			}
		}

		/// <summary>
		/// Leaves the boards DOF sets up itself to DOF, in a new revision made from the active one, and turns DOF's own setup on
		/// (see <see cref="HandOverBoards"/>). What only the cabinet file sets up, such as LED strips, stays.
		/// </summary>
		/// <param name="expectedRevision">The revision the user agreed to change; null for the active one, whichever it is.</param>
		public DofImportReport LeaveBoardsToDof(string expectedRevision = null)
		{
			var report = new DofImportReport();
			// held until Write copied its files, and written over it only
			using var lease = _store.AcquireForReading();
			var active = lease?.Revision;
			if (active == null) {
				report.Error("No DOF configuration is imported.");
				return report;
			}
			if (expectedRevision != null && active.Id != expectedRevision) {
				report.Error(ChangedMeanwhile);
				return report;
			}
			report.Origin = "boards left to DOF";
			var staging = _store.CreateStaging();
			try {
				var config = Read(active);
				if (config.Cabinet == null) {
					report.Error("DOF already sets up all your boards itself.");
					return report;
				}
				var file = config.Cabinet.Name;
				if (!RewritesAlike(config.Cabinet.Xml)) {
					report.Error(AmbiguousWhitespace(file));
					return report;
				}
				var handover = HandOverBoards(config, staging, report, true);
				var connected = ConnectNamedBoards(config, staging, report);
				if (handover?.Changes != true && !connected) {
					report.Error($"DOF already sets up every board it can itself; the others need {file}.");
					return report;
				}
				ResolveShapes(config);
				Analyse(config, WindowsPortNames, report);
				if (!report.HasErrors) {
					Write(config, report, retained: lease, expectedActive: active.Id);
				}
				return report;
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is DofException || e is FormatException) {
				report.Error($"Writing the configuration failed: {e.Message}");
				return report;
			} finally {
				DofConfigStore.TryDelete(staging);
			}
		}

		/// <summary>
		/// What <see cref="LeaveBoardsToDof"/> would change in a cabinet file alone, without a global config; nothing for a file
		/// that is no cabinet.
		/// </summary>
		public static DofBoardHandover PlanLeavingBoardsToDof(string cabinetFile)
			=> Plan(DofXml.Load(cabinetFile), true) ?? DofBoardHandover.None;

		/// <summary>What <see cref="LeaveBoardsToDof"/> would change in a revision; nothing without a cabinet file.</summary>
		public static DofBoardHandover PlanLeavingBoardsToDof(DofRevision revision)
		{
			var config = Read(revision);
			if (config.Cabinet == null) {
				return DofBoardHandover.None;
			}
			var plan = PlanFor(config, true) ?? DofBoardHandover.None;
			// and what it then connects, in the file as it becomes, as LeaveBoardsToDof does
			if (plan.RemovesCabinet || config.Inis.Count == 0) {
				return plan;
			}
			if (!ReadsAsDof(config.Cabinet.Xml)) {
				return plan;
			}
			var cabinet = new XDocument(plan.Changes ? plan.Cabinet : config.Cabinet.Xml);
			var connected = Connect(cabinet, config.Inis);
			return plan.Connecting(connected.Select(c => c.Board).ToList(), connected.Select(c => (c.Type, c.Number)).ToList());
		}

		/// <summary>
		/// What leaving the boards to DOF makes of a configuration's cabinet file (<see cref="Plan"/>), which it keeps where the
		/// global config names more than that file; null for a file that is no cabinet.
		/// </summary>
		private static DofBoardHandover PlanFor(ConfigSet config, bool turnOnAutoConfig)
		{
			var plan = Plan(config.Cabinet?.Xml, turnOnAutoConfig);
			return plan != null && plan.RemovesCabinet && !NamesOnlyTheCabinet(config) ? plan.KeepingTheCabinet() : plan;
		}

		private const string Stopped = "The import was stopped.";

		private static string AmbiguousWhitespace(string file)
			=> $"{file} has white space, an encoding or a namespace prefix that DOF reads differently from VPE, such as &#32;, a tab in an attribute or an encoding other than UTF-8, so VPE leaves it as it is.";

		// Whether VPE can write a cabinet file again for DOF to read it as before.
		private static bool RewritesAlike(XDocument cabinet) => !DofXml.HasAmbiguousWhitespace(cabinet) && !PrefixesItsOwnNamespace(cabinet);

		private const string ChangedMeanwhile = "The configuration changed meanwhile, so this one was not used. Look at it again, then try again.";

		/// <summary>
		/// Sets the serial port of the cabinet's controllers in a copy of the cabinet file in the staging folder. Strict, a
		/// controller that can't take its port is an error and nothing is set; otherwise it is a warning and skipped.
		/// </summary>
		private static bool SetSerialPorts(ConfigSet config, IReadOnlyDictionary<string, string> ports, string staging, DofImportReport report, bool strict)
		{
			// written again, its white space or an element's prefix would read differently to DOF
			if (!RewritesAlike(config.Cabinet.Xml)) {
				if (strict) {
					report.Error(AmbiguousWhitespace(config.Cabinet.Name));
				} else {
					report.Warning(DofReportTopic.General, AmbiguousWhitespace(config.Cabinet.Name) + " Your serial ports were not applied.");
				}
				return false;
			}
			var xml = new XDocument(config.Cabinet.Xml);
			var applied = 0;
			// Found as libdof finds them, by the names as written (DofXml.FirstChild).
			var controllers = DofXml.FirstChild(xml.Root, "OutputControllers")?.Elements().ToList() ?? new List<XElement>();
			foreach (var pair in ports) {
				// By the name the catalog lists it with: libdof's, or the type for one libdof names itself.
				var controller = controllers.FirstOrDefault(c => string.Equals(DofXml.ControllerName(c) ?? DofXml.LiteralName(c), pair.Key, StringComparison.Ordinal));
				string problem = null;
				string element = null;
				if (controller == null) {
					problem = $"{config.Cabinet.Name} sets up no board named \"{pair.Key}\".";
				} else if ((element = DofXml.SerialPortElement(DofXml.LiteralName(controller))) == null) {
					problem = $"{pair.Key} is a {DofXml.LiteralName(controller)}, which has no serial port.";
				} else if (string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Any(c => c < 32 || c >= 128)) {
					problem = $"\"{pair.Value}\" is not a serial port name.";
				}
				if (problem != null) {
					if (strict) {
						report.Error(problem);
						return false;
					}
					report.Warning(DofReportTopic.General, problem + " Its port was not changed.");
					continue;
				}
				var current = DofXml.Value(controller, element);
				report.Info(DofReportTopic.General, string.IsNullOrEmpty(current) ? $"{pair.Key} uses {pair.Value}." : $"{pair.Key} uses {pair.Value} instead of {current}.");
				applied++;
				// The element libdof reads, in the controller's namespace when there is none yet.
				var port = DofXml.FirstChild(controller, element);
				if (port != null) {
					port.Value = pair.Value.Trim();
				} else {
					controller.Add(new XElement(controller.Name.Namespace + element, pair.Value.Trim()));
				}
			}
			var path = Path.Combine(staging, config.Cabinet.Name);
			DofXml.Save(xml, path);
			config.Cabinet = new ConfigFile { Path = path, Name = config.Cabinet.Name, Origin = config.Cabinet.Name, Xml = xml };
			report.SerialPortsApplied = applied > 0;
			return true;
		}

		#region Staging

		private void StageZip(string zipPath, string input, DofImportReport report)
		{
			using (var zip = ZipFile.OpenRead(zipPath)) {
				long total = 0;
				var entries = 0;
				var examples = new SortedSet<string>(StringComparer.Ordinal);
				foreach (var entry in zip.Entries) {
					var name = entry.FullName.Replace('\\', '/');
					if (name.EndsWith("/", StringComparison.Ordinal)) {
						continue;
					}
					// before any limit: an example is never the configuration, and it is not unpacked
					var example = OutermostExamples(Parent(name));
					if (example != null) {
						examples.Add(example);
						continue;
					}
					if (++entries > Limits.MaxEntries) {
						report.Error($"The zip has more than {Limits.MaxEntries} entries, more than a DOF configuration can have.");
						return;
					}
					var relative = SafeRelativePath(name, report);
					if (relative == null) {
						return;
					}
					if (Ignored(relative)) {
						continue;
					}
					if (!Wanted(relative)) {
						report.Info(DofReportTopic.Files, $"Skipped {relative}: not a DOF configuration file.");
						continue;
					}
					if (entry.Length > Limits.MaxFileBytes) {
						report.Error($"{relative} is {entry.Length} bytes, more than the {Limits.MaxFileBytes} a configuration file can have.");
						return;
					}
					var target = Path.Combine(input, relative.Replace('/', Path.DirectorySeparatorChar));
					if (!IsInside(input, target)) {
						report.Error($"The zip entry \"{name}\" leaves the zip's folder.");
						return;
					}
					Directory.CreateDirectory(Path.GetDirectoryName(target));
					using (var from = entry.Open())
					using (var to = File.Create(target)) {
						// The declared length can lie: count what really comes out.
						var copied = CopyBounded(from, to, Limits.MaxFileBytes);
						if (copied < 0) {
							report.Error($"{relative} unpacks to more than {Limits.MaxFileBytes} bytes.");
							return;
						}
						total += copied;
					}
					if (total > Limits.MaxTotalBytes) {
						report.Error($"The zip unpacks to more than {Limits.MaxTotalBytes} bytes.");
						return;
					}
				}
				ReportExamples(examples.Take(MaxListedExamples).ToList(), examples.Count, report);
			}
		}

		/// <summary>
		/// A line per skipped folder of examples, but not a line for each of the folders an import can make up: they
		/// count against no limit.
		/// </summary>
		private static void ReportExamples(IReadOnlyCollection<string> listed, int count, DofImportReport report)
		{
			foreach (var folder in listed) {
				report.Info(DofReportTopic.Files, $"Skipped the folder {folder}: it holds DOF's examples.");
			}
			if (count > listed.Count) {
				report.Info(DofReportTopic.Files, $"Skipped {count - listed.Count} more folders of DOF's examples.");
			}
		}

		private void StageFolder(string folder, string input, DofImportReport report)
		{
			var root = Path.GetFullPath(folder);
			var seen = 0;
			long total = 0;
			// the first few, for the report: the others are only counted, as they count against no limit
			var examples = new List<string>();
			var exampleCount = 0;
			var pending = new Stack<(string dir, int depth)>();
			pending.Push((root, 0));
			while (pending.Count > 0) {
				var (dir, depth) = pending.Pop();
				foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos()) {
					// before it counts against the limits, as its files don't: it's never the configuration
					if (entry is DirectoryInfo example && IsExamples(example.Name) && (entry.Attributes & FileAttributes.ReparsePoint) == 0) {
						if (exampleCount++ < MaxListedExamples) {
							examples.Add(Relative(root, example.FullName));
						}
						continue;
					}
					if (++seen > Limits.MaxEntries) {
						report.Error($"{folder} has more than {Limits.MaxEntries} files and folders; choose the folder that holds the DOF configuration.");
						return;
					}
					// Links could lead out of the folder.
					if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) {
						report.Info(DofReportTopic.Files, $"Skipped {Relative(root, entry.FullName)}: links are not followed.");
						continue;
					}
					if (entry is DirectoryInfo sub) {
						if (Ignored(sub.Name)) {
							continue;
						}
						if (depth + 1 > Limits.MaxDepth) {
							report.Info(DofReportTopic.Files, $"Skipped {Relative(root, sub.FullName)}: nested too deep.");
						} else {
							pending.Push((sub.FullName, depth + 1));
						}
						continue;
					}
					var file = (FileInfo)entry;
					var relative = Relative(root, file.FullName);
					// Outside Windows a backslash is part of a file name, not a separator. No DOF file has one.
					// Checked first: the hidden-file filter splits at backslashes too, and would skip such a name silently.
					if (Path.DirectorySeparatorChar != '\\' && file.FullName.Substring(root.Length).IndexOf('\\') >= 0) {
						report.Info(DofReportTopic.Files, $"Skipped {relative}: the name has a backslash.");
						continue;
					}
					if (Ignored(relative)) {
						continue;
					}
					if (!Wanted(relative)) {
						report.Info(DofReportTopic.Files, $"Skipped {relative}: not a DOF configuration file.");
						continue;
					}
					if (file.Length > Limits.MaxFileBytes) {
						report.Error($"{relative} is {file.Length} bytes, more than the {Limits.MaxFileBytes} a configuration file can have.");
						return;
					}
					total += file.Length;
					if (total > Limits.MaxTotalBytes) {
						report.Error($"{folder} holds more than {Limits.MaxTotalBytes} bytes of configuration files.");
						return;
					}
					var target = Path.Combine(input, file.FullName.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
					if (!IsInside(input, target)) {
						report.Error($"{relative} would be copied outside the import's folder.");
						return;
					}
					Directory.CreateDirectory(Path.GetDirectoryName(target));
					file.CopyTo(target);
				}
			}
			ReportExamples(examples, exampleCount, report);
		}

		// the root object's first member, as the tool writes it: a "type" deeper in another file is not its
		private static readonly Regex CabinetExportType = new Regex("^\\uFEFF?\\s*\\{\\s*\"type\"\\s*:\\s*\"cabinet\"", RegexOptions.CultureInvariant);

		/// <summary>
		/// Whether the file is the cabinet the DOF Config Tool exports as JSON (its toy assignments and settings). The tool
		/// builds the ini files from that on its server, so the export holds no effects DOF could run.
		/// </summary>
		internal static bool IsConfigToolCabinetExport(string path)
		{
			if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) {
				return false;
			}
			try {
				// the type comes first in the tool's export; the start of the file is enough
				var start = new char[256];
				using (var reader = new StreamReader(path)) {
					var read = reader.ReadBlock(start, 0, start.Length);
					return CabinetExportType.IsMatch(new string(start, 0, read));
				}
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
				return false;
			}
		}

		private void StageFile(string path, string input, DofImportReport report)
		{
			var name = Path.GetFileName(path);
			if (IsConfigToolCabinetExport(path)) {
				report.Error($"{name} is the DOF Config Tool's cabinet export: your cabinet's settings in the Config Tool, not a configuration DOF runs. "
					+ "In the Config Tool, generate your configuration and download its zip, then import that.");
				return;
			}
			if (!Wanted(name)) {
				report.Error($"{name} is not a DOF configuration file (ini, XML, zip or image).");
				return;
			}
			var info = new FileInfo(path);
			if (info.Length > Limits.MaxFileBytes) {
				report.Error($"{name} is {info.Length} bytes, more than the {Limits.MaxFileBytes} a configuration file can have.");
				return;
			}
			info.CopyTo(Path.Combine(input, name));
		}

		/// <summary>A zip entry name as a relative path, or null (and an error) if it is absolute or leaves the folder.</summary>
		private string SafeRelativePath(string name, DofImportReport report)
		{
			var segments = name.Split('/');
			var unsafeName = name.StartsWith("/", StringComparison.Ordinal) || name.Contains(":")
				|| segments.Any(s => s.Length == 0 || s == "." || s == ".." || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0);
			if (unsafeName) {
				report.Error($"The zip entry \"{name}\" has an absolute path or leaves the zip's folder.");
				return null;
			}
			if (segments.Length - 1 > Limits.MaxDepth) {
				report.Error($"The zip entry \"{name}\" is nested deeper than {Limits.MaxDepth} folders.");
				return null;
			}
			return name;
		}

		private static bool Ignored(string relative)
		{
			// macOS resource forks and hidden files are never configuration.
			return relative.Split('/', '\\').Any(s => s.StartsWith(".", StringComparison.Ordinal) || s == "__MACOSX");
		}

		private static bool Wanted(string relative)
		{
			var name = Path.GetFileName(relative);
			var extension = Path.GetExtension(name).ToLowerInvariant();
			return DofIniFile.IsIniName(name) || extension == ".xml" || ImageExtensions.Contains(extension) || IsTableMappingsName(name);
		}

		/// <summary>libdof takes the table mappings from the first <c>tablemappings.*</c> file of the ini folder, whatever its extension.</summary>
		private static bool IsTableMappingsName(string name) => name.StartsWith("tablemappings.", StringComparison.OrdinalIgnoreCase);

		private static long CopyBounded(Stream from, Stream to, long max)
		{
			var buffer = new byte[81920];
			long copied = 0;
			int read;
			while ((read = from.Read(buffer, 0, buffer.Length)) > 0) {
				copied += read;
				if (copied > max) {
					return -1;
				}
				to.Write(buffer, 0, read);
			}
			return copied;
		}

		/// <summary>How many staged files a report lists by name.</summary>
		internal const int FoundListed = 100;

		/// <summary>The files staged for the import, so a report shows what the source held and not only what was used.</summary>
		private static string Found(string input)
		{
			var files = Directory.GetFiles(input, "*", SearchOption.AllDirectories)
				.Select(f => Relative(input, f))
				.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
				.ToList();
			if (files.Count == 0) {
				return "Found no DOF configuration files.";
			}
			var listed = string.Join(", ", files.Take(FoundListed));
			var more = files.Count > FoundListed ? $", and {files.Count - FoundListed} more" : "";
			return (files.Count == 1 ? "Found 1 file: " : $"Found {files.Count} files: ") + listed + more + ".";
		}

		/// <summary>A path below root with '/' separators, for messages. Only the platform's separators are replaced.</summary>
		private static string Relative(string root, string path)
		{
			var relative = path.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
		}

		/// <summary>Whether a path, once resolved, lies below a folder.</summary>
		internal static bool IsInside(string folder, string path)
		{
			var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
			var full = Path.GetFullPath(path);
			var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			return full.Length > root.Length && full.StartsWith(root, comparison);
		}

		#endregion

		#region Classification

		/// <summary>
		/// Connects the boards the cabinet file names to the ini files of their numbers where nothing in it does. DOF fires an
		/// ini device through the LedWiz equivalent of its number, and its own setup adds one only for a board it finds that the
		/// cabinet file doesn't name, so the ini file of a named board without one drives nothing. Done as DOF's own setup does
		/// it, for the boards whose number and outputs the cabinet file alone gives: LedWiz, PacDrive, PacLed64 and PacUIO. A
		/// board any toy of the cabinet file already uses, or a device an equivalent already stands for, stays as it is.
		/// </summary>
		/// <returns>Whether it connected any.</returns>
		private static bool ConnectNamedBoards(ConfigSet config, string staging, DofImportReport report)
		{
			if (config.Cabinet?.Xml?.Root == null || config.Inis.Count == 0 || !ReadsAsDof(config.Cabinet.Xml)) {
				return false;
			}
			var xml = new XDocument(config.Cabinet.Xml);
			var connected = Connect(xml, config.Inis);
			foreach (var (name, ini, _, _) in connected) {
				report.Info(DofReportTopic.General, $"{config.Cabinet.Name} names {name} without connecting it to {ini}, so VPE connected them, as DOF does for a board it sets up itself.");
			}
			if (connected.Count == 0) {
				return false;
			}
			var path = Path.Combine(staging, config.Cabinet.Name);
			DofXml.Save(xml, path);
			config.Cabinet = new ConfigFile { Path = path, Name = config.Cabinet.Name, Origin = config.Cabinet.Origin, Xml = xml };
			return true;
		}

		/// <summary>
		/// Adds the equivalents that connect the boards of a cabinet file to their ini files (<see cref="ConnectNamedBoards"/>)
		/// to it: the boards, by name, with the ini file of each.
		/// </summary>
		private static List<(string Board, string Ini, string Type, int Number)> Connect(XDocument xml, IReadOnlyDictionary<int, ConfigFile> inis)
		{
			var root = xml.Root;
			var toys = DofXml.FirstChild(root, "Toys");
			var devices = new HashSet<int>(DofCatalog.CabinetDevices(xml));
			var connected = new List<(string, string, string, int)>();
			foreach (var controller in DofCatalog.CabinetControllers(xml).ToList()) {
				// against the file as it becomes: an equivalent added for one board takes its name for the next
				if (!Connectable(controller, root)) {
					continue;
				}
				var (device, name, outputs, nested, toyName) = NamedBoard(controller).Value;
				if (!inis.TryGetValue(device, out var ini) || devices.Contains(device)) {
					continue;
				}
				var ns = root.Name.Namespace;
				if (toys == null) {
					toys = new XElement(ns + "Toys");
					root.Add(toys);
				}
				var equivalent = new XElement(ns + "Outputs");
				for (var i = 1; i <= outputs; i++) {
					var output = name + "." + i.ToString("00", CultureInfo.InvariantCulture);
					equivalent.Add(new XElement(ns + "LedWizEquivalentOutput",
						new XElement(ns + "OutputName", nested ? name + "\\" + output : output),
						new XElement(ns + "LedWizEquivalentOutputNumber", i.ToString(CultureInfo.InvariantCulture))));
				}
				toys.Add(new XElement(ns + "LedWizEquivalent", new XElement(ns + "Name", toyName),
					new XElement(ns + "LedWizNumber", device.ToString(CultureInfo.InvariantCulture)), equivalent));
				devices.Add(device);
				connected.Add((name, ini.Name, DofXml.LiteralName(controller), Math.Max(DofXml.BoardNumber(controller), 0)));
			}
			return connected;
		}

		/// <summary>
		/// A board of the cabinet file DOF's own setup would connect to an ini device, as it does: the device, the board's
		/// name, its outputs, whether an output is named with the board's name in front, and the equivalent's name. Null for
		/// another board, or one whose number or outputs only the board knows, such as a Pinscape.
		/// </summary>
		private static (int Device, string Name, int Outputs, bool Nested, string ToyName)? NamedBoard(XElement controller)
		{
			int device, outputs;
			var nested = true;
			var suffix = " Equivalent";
			switch (DofXml.LiteralName(controller)) {
				case "LedWiz":
					device = DofXml.BoardNumber(controller);
					if (device < 1 || device > 16) {
						return null;
					}
					outputs = 32;
					break;
				case "PacLed64": {
					var id = DofXml.BoardNumber(controller);
					if (id < 1 || id > 4) {
						return null;
					}
					device = id - 1 + 20;
					outputs = 64;
					suffix = " Equivalent 1";
					break;
				}
				case "PacUIO": {
					var id = DofXml.BoardNumber(controller);
					if (id < 0 || id > 1) {
						return null;
					}
					device = id + 27;
					outputs = 96;
					suffix = " Equivalent 1";
					break;
				}
				case "PacDrive":
					device = 19;
					outputs = 16;
					nested = false;
					break;
				default:
					return null;
			}
			var name = DofXml.BoardName(controller);
			return (device, name, outputs, nested, name + suffix);
		}

		// The boards DOF's own setup finds and sets up. libdof skips one the cabinet file names, so naming one with nothing
		// else keeps DOF from setting it up, and connecting it to the ini file of its number.
		// The controller types libdof loads from a cabinet file (OutputControllerList::CreateController).
		private static readonly HashSet<string> KnownTypes = new HashSet<string>(StringComparer.Ordinal) {
			"NullOutputController", "Pinscape", "PinscapePico", "LedWiz", "DudesCab", "UMXController", "PacLed64", "PacDrive", "PacUIO",
			"FT245RBitbangController", "TeensyStripController", "WemosD1MPStripController", "PinControl", "PinOne", "ArtNet",
		};

		private static readonly HashSet<string> SetUpByDof = new HashSet<string>(StringComparer.Ordinal) {
			"DudesCab", "LedWiz", "PacDrive", "PacLed64", "PacUIO", "Pinscape", "PinscapePico",
		};

		/// <summary>
		/// Whether DOF sets up a board of a cabinet file the same way once the file no longer names it: a board DOF sets up
		/// itself (<see cref="NamesOnly"/>) that no toy uses, or only the LedWiz equivalent DOF would add itself, which then
		/// goes with it. DOF then names it itself, such as <c>LedWiz 01</c>, so no toy may name it so either, and no other
		/// board may have that name, which keeps DOF from adding it.
		/// </summary>
		/// <param name="equivalent">DOF's own equivalent of the board in the cabinet file, or null.</param>
		internal static bool LeftToDof(XElement controller, XElement cabinet, out XElement equivalent)
		{
			equivalent = null;
			if (!NamesOnly(controller)) {
				return false;
			}
			// an LED strip, also one DOF makes itself for a board it finds, takes the brightness schedule the cabinet file
			// sets by the device of the first equivalent libdof has, which DOF setting up a board itself may change
			if (DofXml.FirstChild(cabinet, "ScheduledSettings")?.Elements().Any() == true) {
				return false;
			}
			// a number libdof doesn't take keeps it from loading the board at all: the import says so as long as it is named
			if (!TakesNumber(controller)) {
				return false;
			}
			var name = DofXml.BoardName(controller);
			var own = DofXml.DefaultBoardName(controller);
			if (DofCatalog.CabinetControllers(cabinet.Document).Any(other => other != controller && DofXml.BoardName(other) == own)) {
				return false;
			}
			// a board of the same name takes its outputs where they are named by it, which DOF's own names don't
			if (SharesItsName(controller, cabinet)) {
				return false;
			}
			// another board of its type and number that stays keeps DOF from setting the unit up itself; libdof has one
			// PacDrive, whatever its id
			var type = DofXml.LiteralName(controller);
			var number = DofXml.BoardNumber(controller);
			if (DofCatalog.CabinetControllers(cabinet.Document).Any(other => other != controller && DofXml.LiteralName(other) == type
				&& (type == "PacDrive" || DofXml.BoardNumber(other) == number))) {
				return false;
			}
			if (!ReadsAsDof(cabinet.Document)) {
				return false;
			}
			var users = DofXml.ToyReferences(cabinet).Where(r => DofXml.References(r.Value, name) || DofXml.References(r.Value, own))
				.Select(r => r.Toy).Distinct().ToList();
			if (users.Count == 0) {
				// DOF adds no equivalent of its own where a toy has its name: VPE connects the board while the file names it
				var dofsName = OwnEquivalentName(controller);
				return dofsName == null || !Toys(cabinet).Any(t => DofXml.Text(DofXml.FirstChild(t, "Name")) == dofsName);
			}
			if (users.Count == 1 && IsDofsOwnEquivalent(users[0], controller, cabinet)) {
				// another toy's output named after the equivalent, which VPE describes as one to a toy, keeps it
				var equivalentName = DofXml.Text(DofXml.FirstChild(users[0], "Name"));
				if (equivalentName != null && DofXml.ToyOutputs(cabinet).Any(r => r.Toy != users[0] && r.Output == equivalentName)) {
					return false;
				}
				equivalent = users[0];
				return true;
			}
			return false;
		}

		/// <summary>Whether libdof takes the number of a board it sets up itself: one it reads, in the range of its type.</summary>
		private static bool TakesNumber(XElement controller)
		{
			var number = DofXml.BoardNumber(controller);
			switch (DofXml.LiteralName(controller)) {
				case "PacDrive": return true;
				case "PacUIO": return number >= 0 && number <= 1;
				case "PacLed64": return number >= 1 && number <= 4;
				case "DudesCab": return number >= 1 && number <= 5;
				default: return number >= 1 && number <= 16;
			}
		}

		/// <summary>
		/// Whether a controller of a cabinet file is a board DOF sets up itself, of which the cabinet file says nothing DOF's own
		/// setup doesn't: its name and number at most, no setting such as <c>MinCommandIntervalMs</c>.
		/// </summary>
		private static bool NamesOnly(XElement controller)
		{
			if (!SetUpByDof.Contains(DofXml.LiteralName(controller))) {
				return false;
			}
			if (controller.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name.LocalName != "Name" && a.Name.LocalName != "Id")) {
				return false;
			}
			return controller.Elements().All(e => DofXml.LiteralName(e) == "Name" || DofXml.LiteralName(e) == "Number");
		}

		/// <summary>
		/// What leaving the boards to DOF makes of a cabinet file: takes out the boards DOF sets up the same way itself
		/// (<see cref="LeftToDof"/>). What only a cabinet file sets up stays, such as LED strips, settings and curves; without
		/// any of it, there is nothing left to keep. A cabinet file that turns DOF's own setup off keeps its boards, unless the
		/// setup is to be turned on.
		/// </summary>
		/// <returns>Null for a file that is no cabinet.</returns>
		private static DofBoardHandover Plan(XDocument cabinet, bool turnOnAutoConfig)
		{
			if (cabinet?.Root == null || DofXml.LiteralName(cabinet.Root) != "Cabinet") {
				return null;
			}
			if (!ReadsAsDof(cabinet)) {
				return DofBoardHandover.None;
			}
			var xml = new XDocument(cabinet);
			var root = xml.Root;
			var turnedOn = false;
			if (!DofXml.AutoConfigEnabled(root)) {
				if (!turnOnAutoConfig) {
					return DofBoardHandover.None;
				}
				foreach (var element in root.Elements().Where(e => DofXml.LiteralName(e) == "AutoConfigEnabled").ToList()) {
					element.Remove();
				}
				turnedOn = true;
			}
			var released = new List<string>();
			foreach (var controller in DofCatalog.CabinetControllers(xml).ToList()) {
				if (!LeftToDof(controller, root, out var equivalent)) {
					continue;
				}
				equivalent?.Remove();
				controller.Remove();
				released.Add(DofXml.BoardName(controller));
			}
			// libdof reads nothing else that is not a list: the name, and AutoConfigEnabled, which is on now
			var empty = root.Elements().All(e => DofXml.LiteralName(e) == "Name" || DofXml.LiteralName(e) == "AutoConfigEnabled" || !e.HasElements);
			var kept = DofCatalog.CabinetControllers(xml).Select(DofXml.BoardName).ToList();
			return new DofBoardHandover(released, turnedOn, empty, kept, xml);
		}

		/// <summary>
		/// Whether a toy is the LedWiz equivalent DOF's own setup adds for a board it sets up itself, as <see cref="NamedBoard"/>
		/// tells it: for its device, nothing but the board's outputs on their own numbers, and the only one of that device and
		/// of that name, so DOF adds it again.
		/// </summary>
		private static bool IsDofsOwnEquivalent(XElement toy, XElement controller, XElement root)
		{
			var board = NamedBoard(controller);
			if (board == null || DofXml.LiteralName(toy) != "LedWizEquivalent") {
				return false;
			}
			var (device, name, outputs, _, _) = board.Value;
			if (DofXml.StoiNumber(DofXml.Text(DofXml.FirstChild(toy, "LedWizNumber"))) != device
				|| toy.Elements().Any(e => DofXml.LiteralName(e) != "Name" && DofXml.LiteralName(e) != "LedWizNumber" && DofXml.LiteralName(e) != "Outputs")) {
				return false;
			}
			// all of the board's outputs, each on its own number once, as DOF maps them: one it leaves out stays dark here
			var mapped = new HashSet<int>();
			foreach (var output in DofXml.FirstChild(toy, "Outputs")?.Elements() ?? Enumerable.Empty<XElement>()) {
				if (DofXml.LiteralName(output) != "LedWizEquivalentOutput"
					|| output.Elements().Any(e => DofXml.LiteralName(e) != "OutputName" && DofXml.LiteralName(e) != "LedWizEquivalentOutputNumber")) {
					return false;
				}
				// as libdof reads them: the first text, the number by std::stoi
				var number = DofXml.StoiNumber(DofXml.Text(DofXml.FirstChild(output, "LedWizEquivalentOutputNumber")));
				var own = name + "." + number.ToString("00", CultureInfo.InvariantCulture);
				var outputName = DofXml.Text(DofXml.FirstChild(output, "OutputName"));
				if (number < 1 || number > outputs || !mapped.Add(number)
					|| (outputName != own && outputName != name + "\\" + own && outputName != name + "/" + own)) {
					return false;
				}
			}
			if (mapped.Count != outputs) {
				return false;
			}
			// DOF adds its own only where no equivalent of the device, and no toy of the name it gives its own, is left
			var dofsName = OwnEquivalentName(controller);
			return !Toys(root).Any(other => other != toy
				&& ((DofXml.LiteralName(other) == "LedWizEquivalent" && DofXml.StoiNumber(DofXml.Text(DofXml.FirstChild(other, "LedWizNumber"))) == device)
					|| DofXml.Text(DofXml.FirstChild(other, "Name")) == dofsName));
		}

		/// <summary>The name DOF's own setup gives the LedWiz equivalent it adds for a board, such as <c>LedWiz 01 Equivalent</c>.</summary>
		private static string OwnEquivalentName(XElement controller)
		{
			var board = NamedBoard(controller);
			if (board == null) {
				return null;
			}
			// the suffix of its type, after the name DOF gives the board itself
			return DofXml.DefaultBoardName(controller) + board.Value.ToyName.Substring(board.Value.Name.Length);
		}

		private static IEnumerable<XElement> Toys(XElement cabinet) => DofXml.FirstChild(cabinet, "Toys")?.Elements() ?? Enumerable.Empty<XElement>();

		/// <summary>
		/// Whether VPE connects a board of a cabinet file to the ini file of its device where nothing does, as DOF's own setup
		/// would (<see cref="ConnectNamedBoards"/>): a board whose number and outputs the cabinet file gives, that no toy uses,
		/// and whose equivalent's name no toy has.
		/// </summary>
		internal static bool Connectable(XElement controller, XElement cabinet)
		{
			var board = NamedBoard(controller);
			if (board == null || !ReadsAsDof(cabinet.Document)) {
				return false;
			}
			var (_, name, _, _, toyName) = board.Value;
			// where another board has the same name, libdof finds the first of them by what its equivalent names
			return !Toys(cabinet).Any(t => DofXml.Text(DofXml.FirstChild(t, "Name")) == toyName) && !DofXml.ToyReferences(cabinet).Any(r => DofXml.References(r.Value, name))
				&& !SharesItsName(controller, cabinet);
		}

		// Whether another board libdof loads has the name libdof gives this one.
		private static bool SharesItsName(XElement controller, XElement cabinet)
		{
			var name = DofXml.BoardName(controller);
			// libdof loads a board of a type it knows, except one it sets up itself with a number not of its type
			return DofCatalog.CabinetControllers(cabinet.Document).Any(other => other != controller && KnownTypes.Contains(DofXml.LiteralName(other))
				&& (!SetUpByDof.Contains(DofXml.LiteralName(other)) || TakesNumber(other)) && DofXml.BoardName(other) == name);
		}

		/// <summary>
		/// Whether VPE reads a cabinet file as libdof does, as far as changing its boards goes, which it leaves alone otherwise:
		/// not where tinyxml2 may read it differently (<see cref="DofXml.HasAmbiguousWhitespace"/>), nor where a
		/// board's name has a slash, which makes what an output name finds depend on the other boards' names.
		/// </summary>
		internal static bool ReadsAsDof(XDocument cabinet)
			=> !DofXml.HasAmbiguousWhitespace(cabinet)
				&& !DofCatalog.CabinetControllers(cabinet).Any(c => DofXml.BoardName(c).IndexOfAny(new[] { '\\', '/' }) >= 0)
				&& !PrefixesItsOwnNamespace(cabinet);

		// Whether a file declares a prefix for a namespace its elements are in: saved again, an element may get that prefix,
		// which libdof then doesn't find it by.
		private static bool PrefixesItsOwnNamespace(XDocument cabinet)
		{
			var used = new HashSet<XNamespace>(cabinet.Descendants().Select(e => e.Name.Namespace));
			return cabinet.Descendants().Attributes().Any(a => a.Name.Namespace == XNamespace.Xmlns && used.Contains(XNamespace.Get(a.Value)));
		}

		/// <summary>The ini device DOF fires a board of a cabinet file through, as <see cref="ConnectNamedBoards"/> connects it; 0 for none.</summary>
		internal static int DeviceOf(XElement controller) => NamedBoard(controller)?.Device ?? 0;

		/// <summary>
		/// Leaves the boards DOF sets up itself to DOF (see <see cref="Plan"/>): the configuration keeps a copy of its cabinet
		/// file without them in the staging folder, or no cabinet file when nothing is left in it, and then a global config that
		/// names none.
		/// </summary>
		/// <param name="turnOnAutoConfig">Whether DOF's own setup is turned on where the cabinet file turns it off.</param>
		/// <returns>What changed; null for a cabinet file libdof doesn't read as one.</returns>
		private static DofBoardHandover HandOverBoards(ConfigSet config, string staging, DofImportReport report, bool turnOnAutoConfig)
		{
			var plan = PlanFor(config, turnOnAutoConfig);
			if (plan == null || !plan.Changes) {
				return plan;
			}
			var file = config.Cabinet.Name;
			if (plan.TurnsOnAutoConfig) {
				report.Info(DofReportTopic.General, $"DOF sets up the boards it finds itself again, which {file} had turned off.");
			}
			foreach (var board in plan.Boards) {
				report.Info(DofReportTopic.General, $"DOF sets up {board} itself when it finds it, so {file} no longer names it.");
			}
			// a global config that names more than this file, or another one, keeps it (PlanFor): what it names is checked as it is
			if (plan.RemovesCabinet) {
				config.Cabinet = null;
				var global = config.GlobalConfig?.Xml;
				var patterns = global?.Root?.Elements().Where(e => DofXml.LiteralName(e) == "CabinetConfigFilePattern").ToList();
				if (patterns != null && patterns.Count > 0) {
					var without = new XDocument(global);
					foreach (var element in without.Root.Elements().Where(e => DofXml.LiteralName(e) == "CabinetConfigFilePattern").ToList()) {
						element.Remove();
					}
					var path = Path.Combine(staging, DofGlobalConfig.FileName);
					DofXml.Save(without, path);
					config.GlobalConfig = new ConfigFile { Path = path, Name = config.GlobalConfig.Name, Origin = config.GlobalConfig.Origin, Xml = without };
				}
				report.Info(DofReportTopic.General, $"DOF sets up all your boards itself, so the configuration keeps no {file}.");
			} else {
				var path = Path.Combine(staging, file);
				DofXml.Save(plan.Cabinet, path);
				config.Cabinet = new ConfigFile { Path = path, Name = file, Origin = config.Cabinet.Origin, Xml = plan.Cabinet };
			}
			return plan;
		}

		/// <summary>
		/// Whether every cabinet file pattern of the global config, if any, matches the configuration's cabinet file alone: each
		/// one, as they all go when it does.
		/// </summary>
		private static bool NamesOnlyTheCabinet(ConfigSet config)
		{
			foreach (var element in DofXml.Children(config.GlobalConfig?.Xml?.Root, "CabinetConfigFilePattern")) {
				var pattern = element.Value.Trim();
				if (pattern.Length == 0) {
					continue;
				}
				var resolved = PatternMatches(config, pattern);
				if (resolved.Count != 1 || !resolved[0].Equals(config.Cabinet.Name, StringComparison.OrdinalIgnoreCase)) {
					return false;
				}
			}
			return true;
		}

		/// <summary>The files of the configuration a global config's file pattern matches, as libdof resolves it.</summary>
		private static List<string> PatternMatches(ConfigSet config, string pattern)
		{
			var filePart = DofGlobalConfig.FilePartOf(pattern);
			return filePart == null || filePart.IndexOfAny(new[] { '{', '}' }) >= 0
				? new List<string>()
				: ConfigDirNames(config).Where(n => DofGlobalConfig.Matches(filePart, n)).ToList();
		}

		/// <summary>
		/// Leaves the cabinet files and the global config out of a download. The Config Tool's zip brings the ini files and
		/// what they use, such as shapes and table mappings; which boards DOF drives, and how, is the cabinet's and the global
		/// config's, which the user keeps when importing a download, as asked.
		/// </summary>
		private static void LeaveOutRouting(ConfigSet set, string origin, DofImportReport report)
		{
			var left = set.Cabinets.Select(f => f.Origin).ToList();
			if (set.GlobalConfig != null) {
				left.Add(set.GlobalConfig.Origin);
			}
			if (left.Count == 0) {
				return;
			}
			set.Cabinets.Clear();
			set.Cabinet = null;
			set.GlobalConfig = null;
			report.Warning(DofReportTopic.Files, $"Left out of the download from {origin}: {string.Join(", ", left)}. "
				+ "A download brings the ini files and what they use; how your boards are set up stays as it is.");
		}

		private sealed class ConfigSet
		{
			public readonly SortedDictionary<int, ConfigFile> Inis = new SortedDictionary<int, ConfigFile>();
			public readonly List<ConfigFile> LegacyInis = new List<ConfigFile>();
			public ConfigFile GlobalConfig;
			/// <summary>The cabinet files of an import, of which <see cref="SelectCabinet"/> picks <see cref="Cabinet"/>.</summary>
			public readonly List<ConfigFile> Cabinets = new List<ConfigFile>();
			public ConfigFile Cabinet;
			/// <summary>Whether <see cref="SelectCabinet"/> picked none of the cabinet files the import brought or the merge kept.</summary>
			public bool SkippedCabinets;
			public ConfigFile TableMappings;
			public ConfigFile Shapes;
			public ConfigFile ShapesBitmap;
			public readonly Dictionary<string, ConfigFile> TableConfigs = new Dictionary<string, ConfigFile>(StringComparer.OrdinalIgnoreCase);
			public readonly Dictionary<string, ConfigFile> Images = new Dictionary<string, ConfigFile>(StringComparer.OrdinalIgnoreCase);
		}

		private sealed class ConfigFile
		{
			/// <summary>Where the content is now.</summary>
			public string Path;
			/// <summary>The name in the revision.</summary>
			public string Name;
			/// <summary>Where it came from, for messages.</summary>
			public string Origin;
			public DofIniFile Ini;
			public XDocument Xml;
		}

		/// <summary>
		/// The files the import reads, those of the configuration folder first. The configuration folder is the shallowest
		/// one with a directoutputconfig ini file (a ledcontrol one if there is none), or the one named Config among several.
		/// Other folders with ini files are other configurations and an Examples folder holds DOF's examples: they are
		/// skipped, so their files of the same names don't clash with the configuration's. Without a single configuration
		/// folder, all files are read.
		/// </summary>
		private static (IReadOnlyList<string> Files, string Config) ConfigFiles(string input, DofImportReport report)
		{
			var files = Directory.GetFiles(input, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal).ToList();
			var inis = files
				.Select(f => (Folder: Relative(input, System.IO.Path.GetDirectoryName(f)), Name: System.IO.Path.GetFileName(f)))
				.Where(f => DofIniFile.IsIniName(f.Name) && DofIniFile.DeviceOf(f.Name, out _) >= 0)
				.Select(f => (f.Folder, Legacy: DofIniFile.DeviceOf(f.Name, out var legacy) >= 0 && legacy))
				.ToList();
			var folders = inis.Select(i => i.Folder).Distinct(StringComparer.Ordinal).ToList();
			// DOF's examples are never the configuration
			var own = inis.Where(i => !InExamples(i.Folder)).ToList();
			var current = own.Where(i => !i.Legacy).Select(i => i.Folder).Distinct(StringComparer.Ordinal).ToList();
			var candidates = current.Count > 0 ? current : own.Select(i => i.Folder).Distinct(StringComparer.Ordinal).ToList();
			if (candidates.Count == 0) {
				return (WithoutExamples(input, files, report), null);
			}
			var depth = candidates.Min(Depth);
			var shallowest = candidates.Where(f => Depth(f) == depth).ToList();
			// next to others, the one DOF's installer makes
			if (shallowest.Count > 1) {
				shallowest = shallowest.Where(f => string.Equals(LastSegment(f), "Config", StringComparison.OrdinalIgnoreCase)).ToList();
			}
			if (shallowest.Count != 1) {
				return (WithoutExamples(input, files, report), null);
			}
			var config = shallowest[0];
			var mine = new List<string>();
			var others = new List<string>();
			var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
			foreach (var file in files) {
				var folder = Relative(input, System.IO.Path.GetDirectoryName(file));
				if (folder == config) {
					mine.Add(file);
					continue;
				}
				// the outermost folder on the file's way that is another configuration or examples, below where the ways part
				string other = null;
				for (var f = folder; f.Length > 0 && !IsWithin(config, f); f = Parent(f)) {
					if (folders.Contains(f) || IsExamples(f)) {
						other = f;
					}
				}
				if (other == null) {
					others.Add(file);
					continue;
				}
				skipped[other] = skipped.TryGetValue(other, out var count) ? count + 1 : 1;
			}
			var where = config.Length == 0 ? "the imported folder itself" : config;
			foreach (var pair in skipped) {
				report.Info(DofReportTopic.Files, $"Skipped the folder {pair.Key} ({(pair.Value == 1 ? "1 file" : $"{pair.Value} files")}): it is not the configuration folder, which is {where}.");
			}
			mine.AddRange(others);
			return (mine, config);
		}

		/// <summary>All files but DOF's examples, for an import without a single configuration folder.</summary>
		private static IReadOnlyList<string> WithoutExamples(string input, List<string> files, DofImportReport report)
		{
			var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
			var kept = new List<string>();
			foreach (var file in files) {
				string examples = null;
				for (var f = Relative(input, System.IO.Path.GetDirectoryName(file)); f.Length > 0; f = Parent(f)) {
					if (IsExamples(f)) {
						examples = f;
					}
				}
				if (examples == null) {
					kept.Add(file);
				} else {
					skipped[examples] = skipped.TryGetValue(examples, out var count) ? count + 1 : 1;
				}
			}
			foreach (var pair in skipped) {
				report.Info(DofReportTopic.Files, $"Skipped the folder {pair.Key} ({(pair.Value == 1 ? "1 file" : $"{pair.Value} files")}): it holds DOF's examples.");
			}
			return kept;
		}

		private static string Parent(string relative) => relative.LastIndexOf('/') < 0 ? "" : relative.Substring(0, relative.LastIndexOf('/'));

		private static string LastSegment(string relative) => relative.Substring(relative.LastIndexOf('/') + 1);

		private const int MaxListedExamples = 10;

		private static bool IsExamples(string relative) => LastSegment(relative).Equals("Examples", StringComparison.OrdinalIgnoreCase) || LastSegment(relative).Equals("Example", StringComparison.OrdinalIgnoreCase);

		private static bool InExamples(string relative) => OutermostExamples(relative) != null;

		/// <summary>The outermost examples folder <paramref name="relative"/> is or lies in, or null.</summary>
		private static string OutermostExamples(string relative)
		{
			string examples = null;
			for (var f = relative; f.Length > 0; f = Parent(f)) {
				if (IsExamples(f)) {
					examples = f;
				}
			}
			return examples;
		}

		/// <summary>Whether a relative folder is <paramref name="folder"/> or lies below it.</summary>
		private static bool IsWithin(string path, string folder) => folder.Length == 0 || path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal);

		/// <summary>How many folders deep a relative folder is; the root is 0.</summary>
		private static int Depth(string relative) => relative.Length == 0 ? 0 : relative.Count(c => c == '/') + 1;

		private ConfigSet Classify(string input, DofImportReport report)
		{
			var set = new ConfigSet();
			var byName = new Dictionary<string, ConfigFile>(StringComparer.OrdinalIgnoreCase);
			var globalConfigs = new List<ConfigFile>();
			var cabinets = set.Cabinets;
			var shapes = new List<ConfigFile>();
			var mappings = new List<ConfigFile>();

			var (paths, config) = ConfigFiles(input, report);
			foreach (var path in paths) {
				var origin = Relative(input, path);
				var name = System.IO.Path.GetFileName(path);
				if (name.Any(c => c >= 128)) {
					report.Warning(DofReportTopic.Files, $"Skipped {origin}: libdof cannot open file names with non-ASCII characters on every platform.");
					continue;
				}
				// One configuration is one folder: the same name twice must be the same file.
				if (byName.TryGetValue(name, out var existing)) {
					// the configuration folder's own file comes first and wins
					if (config != null && Relative(input, System.IO.Path.GetDirectoryName(existing.Path)) == config && Relative(input, System.IO.Path.GetDirectoryName(path)) != config) {
						if (!File.ReadAllBytes(existing.Path).SequenceEqual(File.ReadAllBytes(path))) {
							report.Info(DofReportTopic.Files, $"Skipped {origin}: the configuration folder has its own {name}.");
						}
						continue;
					}
					if (!File.ReadAllBytes(existing.Path).SequenceEqual(File.ReadAllBytes(path))) {
						report.Error($"The import has two different files named {name} ({existing.Origin} and {origin}). Import the folder of one configuration.");
						return set;
					}
					continue;
				}
				var file = new ConfigFile { Path = path, Name = name, Origin = origin };
				byName[name] = file;

				if (DofIniFile.IsIniName(name)) {
					var device = DofIniFile.DeviceOf(name, out var legacy);
					if (device < 0) {
						report.Warning(DofReportTopic.Files, $"Skipped {origin}: libdof only loads ini files whose name ends with a device number.");
						continue;
					}
					try {
						file.Ini = DofIniFile.Load(path);
					} catch (FormatException e) {
						report.Error(e.Message);
						return set;
					}
					if (legacy) {
						set.LegacyInis.Add(file);
					} else if (set.Inis.TryGetValue(device, out var other)) {
						report.Error($"{other.Origin} and {origin} are both device {device}; libdof would use only one of them.");
						return set;
					} else {
						set.Inis[device] = file;
					}
					continue;
				}

				var extension = System.IO.Path.GetExtension(name).ToLowerInvariant();
				if (extension != ".xml" && IsTableMappingsName(name)) {
					try {
						file.Xml = DofXml.Load(path);
					} catch (Exception e) when (e is System.Xml.XmlException || e is InvalidOperationException) {
						report.Info(DofReportTopic.Files, $"Skipped {origin}: not a table mapping XML document.");
						continue;
					}
					if (DofXml.KindOf(file.Xml) == DofXmlKind.TableMappings) {
						mappings.Add(file);
					} else {
						report.Info(DofReportTopic.Files, $"Skipped {origin}: not a table mapping XML document (root element <{file.Xml.Root?.Name.LocalName}>).");
					}
					continue;
				}
				if (extension != ".xml") {
					set.Images[name] = file;
					continue;
				}
				try {
					file.Xml = DofXml.Load(path);
				} catch (Exception e) when (e is System.Xml.XmlException || e is InvalidOperationException) {
					report.Error(DofXml.Describe(origin, e).Message);
					return set;
				}
				switch (DofXml.KindOf(file.Xml)) {
					case DofXmlKind.GlobalConfig: globalConfigs.Add(file); break;
					case DofXmlKind.Cabinet: cabinets.Add(file); break;
					case DofXmlKind.Shapes: shapes.Add(file); break;
					case DofXmlKind.TableMappings: mappings.Add(file); break;
					case DofXmlKind.Table:
						set.TableConfigs[System.IO.Path.GetFileNameWithoutExtension(name)] = file;
						break;
					default:
						report.Info(DofReportTopic.Files, $"Skipped {origin}: an XML file DOF does not use (root element <{file.Xml.Root?.Name.LocalName}>).");
						break;
				}
			}

			if (set.Inis.Count > 0 && set.LegacyInis.Count > 0) {
				report.Info(DofReportTopic.Files, $"Skipped {string.Join(", ", set.LegacyInis.Select(f => f.Origin))}: libdof reads ledcontrol ini files only when there is no directoutputconfig ini.");
				set.LegacyInis.Clear();
			}
			foreach (var legacy in set.LegacyInis) {
				if (set.Inis.ContainsKey(legacy.Ini.Device)) {
					report.Error($"Two legacy ini files are device {legacy.Ini.Device}.");
					return set;
				}
				set.Inis[legacy.Ini.Device] = legacy;
			}

			set.GlobalConfig = Pick(globalConfigs, "global config", f => f.Name.Equals(DofGlobalConfig.FileName, StringComparison.OrdinalIgnoreCase), report, false);
			// The cabinet is picked once the global config that applies is known, which a merge can keep (SelectCabinet).
			var shapesName = DofGlobalConfig.FileNameOf(DofXml.Value(set.GlobalConfig?.Xml.Root, "ShapeDefinitionFilePattern"));
			set.Shapes = Pick(shapes, "shape definition", f => f.Name.Equals(shapesName ?? "DirectOutputShapes.xml", StringComparison.OrdinalIgnoreCase), report, false);
			set.TableMappings = Pick(mappings, "table mapping", f => f.Name.Equals("tablemappings.xml", StringComparison.OrdinalIgnoreCase), report, false);
			if (set.TableMappings != null && !set.TableMappings.Name.Equals("tablemappings.xml", StringComparison.OrdinalIgnoreCase)) {
				report.Info(DofReportTopic.Files, $"{set.TableMappings.Origin} is imported as tablemappings.xml, the name libdof looks for.");
			}
			if (set.TableMappings != null) {
				set.TableMappings.Name = "tablemappings.xml";
			}
			return set;
		}

		/// <summary>
		/// Pairs the shape definitions with their bitmap, once the imported and the kept files are merged: libdof takes
		/// the bitmap with the XML's name and .png, whatever the XML names.
		/// </summary>
		private static void ResolveShapes(ConfigSet set)
		{
			if (set.ShapesBitmap != null) {
				set.Images[set.ShapesBitmap.Name] = set.ShapesBitmap;
				set.ShapesBitmap = null;
			}
			if (set.Shapes == null) {
				return;
			}
			var png = System.IO.Path.GetFileNameWithoutExtension(set.Shapes.Name) + ".png";
			if (set.Images.TryGetValue(png, out var bitmap)) {
				set.ShapesBitmap = bitmap;
				set.Images.Remove(png);
			}
		}

		/// <summary>
		/// Picks the cabinet from the imported cabinet files and the one a merge keeps, as libdof resolves the cabinet
		/// pattern of the global config that applies (the imported one, or the kept one) against the files the
		/// configuration ends with. Without a pattern, an imported cabinet replaces the kept one.
		/// </summary>
		/// <param name="retained">The previous configuration's cabinet, or null.</param>
		private static void SelectCabinet(ConfigSet set, ConfigFile retained, DofImportReport report)
		{
			var candidates = set.Cabinets.ToList();
			if (retained != null && !candidates.Any(f => f.Name.Equals(retained.Name, StringComparison.OrdinalIgnoreCase))) {
				candidates.Add(retained);
			}
			var pattern = DofGlobalConfig.FilePartOf(DofXml.Value(set.GlobalConfig?.Xml.Root, "CabinetConfigFilePattern"));
			if (pattern == null) {
				set.Cabinet = set.Cabinets.Count == 0
					? retained
					: Pick(set.Cabinets, "cabinet", f => f.Name.Equals("Cabinet.xml", StringComparison.OrdinalIgnoreCase), report, true);
				return;
			}
			// The global config says which cabinet: only the file it names or matches is it, never another one that
			// happens to be there. A placeholder resolves to nothing (the analysis reports it).
			var matching = pattern.IndexOfAny(new[] { '{', '}' }) >= 0
				? new List<ConfigFile>()
				: candidates.Where(f => DofGlobalConfig.Matches(pattern, f.Name)).ToList();
			if (matching.Count > 1) {
				report.Error($"The global config's \"{pattern}\" matches several files that set up boards ({string.Join(", ", matching.Select(f => f.Origin))}); DOF would take whichever it lists first. Name one file in the global config.");
			}
			set.Cabinet = matching.Count == 1 ? matching[0] : null;
			set.SkippedCabinets = set.Cabinet == null && candidates.Count > 0;
			var skipped = set.Cabinets.Where(f => f != set.Cabinet).Select(f => f.Origin).ToList();
			if (skipped.Count > 0 && matching.Count <= 1) {
				report.Info(DofReportTopic.Files, $"Skipped {string.Join(", ", skipped)}: the global config sets up your boards with \"{pattern}\".");
			}
		}

		/// <summary>
		/// The files a configuration puts into its <c>directoutputconfig</c> folder, with their names there, the global
		/// config the import writes included (as a null file).
		/// </summary>
		private static IEnumerable<(ConfigFile File, string Name)> ConfigDirFiles(ConfigSet set)
		{
			foreach (var file in set.Inis.Values.Concat(new[] { set.Cabinet, set.TableMappings, set.Shapes }).Concat(set.Images.Values)) {
				if (file != null) {
					yield return (file, file.Name);
				}
			}
			if (set.Shapes != null && set.ShapesBitmap != null) {
				yield return (set.ShapesBitmap, System.IO.Path.GetFileNameWithoutExtension(set.Shapes.Name) + ".png");
			}
			yield return (null, DofGlobalConfig.FileName);
		}

		/// <summary>The names of the files a configuration puts into its <c>directoutputconfig</c> folder.</summary>
		private static IEnumerable<string> ConfigDirNames(ConfigSet set) => ConfigDirFiles(set).Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase);

		/// <summary>Rejects a configuration of which two files would get the same name in its folder, which a revision cannot hold.</summary>
		private static void CheckNames(ConfigSet set, DofImportReport report)
		{
			foreach (var group in ConfigDirFiles(set).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)) {
				var files = string.Join(" and ", group.Where(f => f.File != null).Select(f => f.File.Origin).Distinct());
				report.Error(group.Any(f => f.File == null)
					? $"{files} would be stored as {group.Key}, the name of the global config the player writes for DOF. Rename the file."
					: $"{files} would all be stored as {group.Key}. Rename all but one.");
			}
		}

		private static ConfigFile Pick(List<ConfigFile> files, string what, Func<ConfigFile, bool> preferred, DofImportReport report, bool ambiguousIsError)
		{
			if (files.Count <= 1) {
				return files.FirstOrDefault();
			}
			var pick = files.FirstOrDefault(preferred);
			if (pick != null) {
				report.Info(DofReportTopic.Files, $"Several {what} files: using {pick.Origin}, skipped {string.Join(", ", files.Where(f => f != pick).Select(f => f.Origin))}.");
				return pick;
			}
			var names = string.Join(", ", files.Select(f => f.Origin));
			if (ambiguousIsError) {
				report.Error($"The import has several {what} files ({names}) and nothing says which one to use.");
				return null;
			}
			report.Warning(DofReportTopic.Files, $"Several {what} files ({names}): using {files[0].Origin}.");
			return files[0];
		}

		#endregion

		#region Merge and analysis

		/// <param name="previous">The active configuration to merge into, or null when the import replaces it.</param>
		/// <param name="hasActive">Whether a configuration is active, merged into or not.</param>
		private static ConfigSet Merge(ConfigSet imported, DofRevision previous, bool hasActive, DofImportReport report)
		{
			if (previous == null) {
				SelectCabinet(imported, null, report);
				if (imported.Inis.Count == 0) {
					// a folder with only the cabinet is the common case: it can still be added to the active configuration
					report.Error("The import has no DOF ini file (directoutputconfig.ini or directoutputconfigN.ini), so DOF would have nothing to do."
						+ (hasActive && imported.Cabinets.Count == 1
							? $" To add {imported.Cabinets[0].Origin} to the active configuration, import it alone instead of the folder."
							: ""));
				}
				return imported;
			}
			var old = Read(previous);
			var kept = new List<string>();
			if (imported.Inis.Count == 0) {
				foreach (var pair in old.Inis) {
					imported.Inis[pair.Key] = pair.Value;
				}
				if (old.Inis.Count > 0) {
					kept.Add("the ini files");
				}
			} else {
				// the ini files go together: a device the import has none for is no longer driven
				var dropped = old.Inis.Keys.Where(device => !imported.Inis.ContainsKey(device)).ToList();
				if (dropped.Count > 0) {
					// said before the import is checked: it may still be refused
					report.Warning(DofReportTopic.Files, "Once imported, " + (dropped.Count == 1 ? $"device {dropped[0]} is" : $"devices {string.Join(", ", dropped)} are")
						+ " no longer configured: the import has no ini file for " + (dropped.Count == 1 ? "it" : "them") + ", and its ini files replace all of the previous ones.");
				}
			}
			if (imported.GlobalConfig == null && old.GlobalConfig != null) {
				imported.GlobalConfig = old.GlobalConfig;
				kept.Add("the global config");
			}
			// After the global config: the one that applies says which cabinet.
			SelectCabinet(imported, old.Cabinet, report);
			if (imported.Cabinet != null && imported.Cabinet == old.Cabinet) {
				kept.Add(old.Cabinet.Name);
			}
			if (imported.TableMappings == null && old.TableMappings != null) {
				imported.TableMappings = old.TableMappings;
				kept.Add("the table mappings");
			}
			if (imported.Shapes == null && old.Shapes != null) {
				imported.Shapes = old.Shapes;
				kept.Add("the shape definitions");
			}
			foreach (var pair in old.TableConfigs) {
				if (!imported.TableConfigs.ContainsKey(pair.Key)) {
					imported.TableConfigs[pair.Key] = pair.Value;
				}
			}
			foreach (var pair in old.Images) {
				if (!imported.Images.ContainsKey(pair.Key)) {
					imported.Images[pair.Key] = pair.Value;
				}
			}
			if (kept.Count > 0) {
				report.Info(DofReportTopic.Files, $"Kept from the previous configuration: {string.Join(", ", kept)}.");
			}
			if (imported.Inis.Count == 0) {
				report.Error("The configuration has no DOF ini file (directoutputconfig.ini or directoutputconfigN.ini), so DOF would have nothing to do.");
			}
			return imported;
		}

		/// <summary>
		/// The warning about the ini files and the cabinet of the active configuration that an import replacing it no longer
		/// has, or null: importing a folder after a zip drops the zip's ini files, which is easy to miss.
		/// </summary>
		private static string Replaced(DofRevision active, ConfigSet config)
		{
			DofCatalog old;
			string origin;
			try {
				old = DofCatalog.Load(active);
				origin = active.ReadOrigin() ?? $"revision {active.Id}";
			} catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException || e is System.Xml.XmlException || e is InvalidOperationException) {
				// a damaged old revision is no reason to refuse a good import; only the warning is lost
				return null;
			}
			var dropped = old.Devices
				.Select(d => d.FileName)
				.Where(n => !config.Inis.Values.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase)))
				.ToList();
			if (old.HasCabinet && config.Cabinet == null) {
				dropped.Add(old.CabinetFile ?? "its Cabinet.xml");
			}
			if (dropped.Count == 0) {
				return null;
			}
			return $"Importing a folder replaces the whole configuration: {string.Join(", ", dropped)} of the previous one ({origin}) "
				+ "are no longer used.";
		}

		/// <summary>The files of an existing revision as a configuration set, for merging.</summary>
		private static ConfigSet Read(DofRevision revision)
		{
			var set = new ConfigSet();
			foreach (var path in Directory.GetFiles(revision.ConfigDir)) {
				var name = Path.GetFileName(path);
				var file = new ConfigFile { Path = path, Name = name, Origin = name };
				if (DofIniFile.IsIniName(name)) {
					var device = DofIniFile.DeviceOf(name, out _);
					if (device >= 0) {
						file.Ini = DofIniFile.Load(path);
						set.Inis[device] = file;
					}
					continue;
				}
				if (name.Equals(DofGlobalConfig.FileName, StringComparison.OrdinalIgnoreCase)) {
					continue;
				}
				if (!name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) {
					set.Images[name] = file;
					continue;
				}
				file.Xml = DofXml.Load(path);
				switch (DofXml.KindOf(file.Xml)) {
					case DofXmlKind.Cabinet: set.Cabinet = file; break;
					case DofXmlKind.Shapes: set.Shapes = file; break;
					case DofXmlKind.TableMappings: set.TableMappings = file; break;
				}
			}
			var source = Path.Combine(revision.BasePath, DofRevision.SourceFolder, DofGlobalConfig.FileName);
			if (File.Exists(source)) {
				set.GlobalConfig = new ConfigFile { Path = source, Name = DofGlobalConfig.FileName, Origin = DofGlobalConfig.FileName, Xml = DofXml.Load(source) };
			}
			if (Directory.Exists(revision.TablesDir)) {
				foreach (var path in Directory.GetFiles(revision.TablesDir, "*.xml")) {
					var name = Path.GetFileName(path);
					set.TableConfigs[Path.GetFileNameWithoutExtension(name)] = new ConfigFile { Path = path, Name = name, Origin = name };
				}
			}
			return set;
		}

		private static void Analyse(ConfigSet config, bool windowsPorts, DofImportReport report)
		{
			CheckNames(config, report);
			foreach (var ini in config.Inis.Values) {
				if (!ini.Ini.HasColorSection) {
					report.Warning(DofReportTopic.General, $"{ini.Name} has no colours ([Colors DOF] section), so DOF skips the whole file and device {ini.Ini.Device} stays dark.");
				} else if (!ini.Ini.HasConfigRows) {
					report.Warning(DofReportTopic.General, $"{ini.Name} has no rows in its [Config DOF] section (or [Config outs] without one), so DOF skips the whole file and device {ini.Ini.Device} stays dark.");
				}
				if (!ini.Ini.HasVersionSection) {
					report.Warning(DofReportTopic.General, $"{ini.Name} has no [version] section; it may be an old or hand-made file.");
				}
				if (ini.Ini.MinDofVersion != null) {
					report.Info(DofReportTopic.General, $"{ini.Name} asks for DOF {ini.Ini.MinDofVersion} or newer; the player uses libdof, which reads the same format.");
				}
				if (ini.Ini.UnknownSections.Count > 0) {
					report.Info(DofReportTopic.General, $"{ini.Name}: libdof ignores the sections {string.Join(", ", ini.Ini.UnknownSections)}.");
				}
			}

			var global = config.GlobalConfig?.Xml;
			foreach (var (element, pattern) in DofGlobalConfig.Patterns(global)) {
				switch (element) {
					case "CabinetConfigFilePattern": {
						// Resolved as libdof resolves it, against the files the merge ends with: a cabinet kept from the previous
						// import is not the one asked for when the global config names, or matches, another file.
						var filePart = DofGlobalConfig.FilePartOf(pattern);
						var resolved = PatternMatches(config, pattern);
						var matches = config.Cabinet != null && resolved.Count == 1 && resolved[0].Equals(config.Cabinet.Name, StringComparison.OrdinalIgnoreCase);
						var named = filePart ?? pattern;
						if (matches) {
							report.Info(DofReportTopic.Relocation, $"The global config sets up your boards with \"{pattern}\", which is {config.Cabinet.Name} of this configuration.");
							break;
						}
						if (config.Cabinet == null && resolved.Count == 0 && !config.SkippedCabinets) {
							// As DOF does when the file isn't there: it sets up the boards it finds itself. DOF's installer names one in
							// the global config whether there is one or not. One the import brings or the merge keeps is no file to drop.
							report.Info(DofReportTopic.Relocation, $"The global config names {named} for your boards, which the configuration doesn't have, so DOF sets up the boards it finds itself.");
							break;
						}
						// Another file than the configuration's would set up the boards, or none would where the configuration has
						// one: neither is what this configuration describes.
						report.Info(DofReportTopic.Relocation, $"The global config sets up your boards with \"{pattern}\", which is not part of this configuration.");
						report.Error(resolved.Count > 1
							? $"The global config's \"{pattern}\" matches several files of the configuration ({string.Join(", ", resolved)}); DOF would take whichever it lists first. Name one file in the global config."
							: resolved.Count == 1 && config.Cabinet != null
								? $"The global config names {resolved[0]} for your boards, but the configuration's is {config.Cabinet.Name}. Import {resolved[0]} too, or the global config that names {config.Cabinet.Name}."
								: resolved.Count == 1
									? $"The global config names {resolved[0]} for your boards, which sets up no boards."
									: config.Cabinet == null
										? $"The global config names {named} for your boards, which the configuration doesn't have. Import {named} too."
										: $"The global config names {named} for your boards, but the configuration's is {config.Cabinet.Name}. Import {named} too, or the global config that names {config.Cabinet.Name}.");
						break;
					}
					case "TableConfigFilePatterns":
						report.Info(DofReportTopic.Relocation, $"Table config pattern \"{pattern}\": the player loads no table configs; the ini rows drive the outputs.");
						break;
					case "LogFilePattern":
						report.Info(DofReportTopic.Relocation, "The log goes to the player's log instead of a file.");
						break;
					case "ShapeDefinitionFilePattern":
						if (config.Shapes == null) {
							report.Warning(DofReportTopic.Unresolved, $"The global config names the shapes file \"{pattern}\", which the import does not have.");
						}
						break;
					case "IniFilesPath":
						report.Info(DofReportTopic.Relocation, $"Ini folder \"{pattern}\" is this configuration's folder.");
						break;
				}
			}

			if (config.Shapes != null) {
				var stem = Path.GetFileNameWithoutExtension(config.Shapes.Name);
				var bitmap = DofGlobalConfig.FileNameOf(DofXml.Value(config.Shapes.Xml.Root, "BitmapFilePattern"));
				if (bitmap != null && !Path.GetFileNameWithoutExtension(bitmap).Equals(stem, StringComparison.OrdinalIgnoreCase)) {
					report.Warning(DofReportTopic.Unresolved, $"{config.Shapes.Name} names the bitmap {bitmap}, but libdof always uses {stem}.png.");
				}
				if (config.ShapesBitmap == null) {
					report.Warning(DofReportTopic.Unresolved, $"{stem}.png is missing, so shape effects of {config.Shapes.Name} show nothing.");
				}
			}

			if (config.Cabinet != null) {
				AnalyseCabinet(config.Cabinet, windowsPorts, report);
				var legacy = config.Inis.Values.Any(f => DofIniFile.DeviceOf(f.Name, out var isLegacy) >= 0 && isLegacy);
				foreach (var device in DofCatalog.CabinetDevices(config.Cabinet.Xml).Where(d => !config.Inis.ContainsKey(d))) {
					report.Warning(DofReportTopic.General, DofCatalog.CabinetDeviceWithoutIni(device, legacy, config.Cabinet.Name));
				}
			}
			foreach (var table in config.TableConfigs.Values) {
				report.Warning(DofReportTopic.Unsupported, $"Table config {table.Name} is kept but not loaded: the player does not load table configs yet, so the ini rows drive the outputs instead.");
			}
		}

		private static void AnalyseCabinet(ConfigFile cabinet, bool windowsPorts, DofImportReport report)
		{
			var root = cabinet.Xml.Root;
			if (DofXml.FirstChild(root, "TableOverrideSettings")?.HasElements == true) {
				report.Warning(DofReportTopic.Unsupported, $"{cabinet.Name} has table override settings, which libdof ignores.");
			}
			var controllers = DofXml.FirstChild(root, "OutputControllers");
			if (controllers != null) {
				foreach (var controller in controllers.Elements()) {
					var type = DofXml.LiteralName(controller);
					var name = DofXml.ControllerName(controller) ?? type;
					var port = DofXml.SerialPortOf(controller);
					if (!string.IsNullOrEmpty(port) && !windowsPorts && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase)) {
						report.Warning(DofReportTopic.Unresolved, $"{cabinet.Name}: {name} uses {port}, a Windows port name; set its serial port for this computer.");
					}
					if (StubbedControllers.Contains(type)) {
						report.Warning(DofReportTopic.Unsupported, $"{cabinet.Name}: {name} is a {type}, which libdof does not implement; it never finds its device.");
					} else if (!SupportedControllers.Contains(type)) {
						report.Warning(DofReportTopic.Unsupported, $"{cabinet.Name}: {name} is a {type}, which libdof does not support; it is skipped.");
					}
				}
			}
			var toys = DofXml.FirstChild(root, "Toys");
			if (toys != null) {
				var skipped = toys.Elements().Select(DofXml.LiteralName).Where(t => !SupportedToys.Contains(t)).Distinct().ToList();
				if (skipped.Count > 0) {
					report.Warning(DofReportTopic.Unsupported, $"{cabinet.Name} defines toys libdof only builds from the ini files and skips here: {string.Join(", ", skipped)}.");
				}
			}
		}

		/// <summary>
		/// libdof takes the rows of the first matching tier for all devices: an exact ROM match anywhere ends the search,
		/// so a device with only a shorter row for that ROM stays dark for it. VPX behaves the same; the report says
		/// where it happens.
		/// </summary>
		private static void AnalyseRomMatching(IReadOnlyList<DofRomRow> rows, DofImportReport report)
		{
			// One device cannot shadow itself.
			if (rows.Select(r => r.Device).Distinct().Count() < 2) {
				return;
			}
			// Every row that can match a ROM is named like a prefix of it (ignoring case), so the candidates of a ROM are
			// the rows named like one of its prefixes, kept in file order.
			var byName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
			for (var i = 0; i < rows.Count; i++) {
				if (!byName.TryGetValue(rows[i].Rom, out var indices)) {
					byName[rows[i].Rom] = indices = new List<int>();
				}
				indices.Add(i);
			}
			// Only the lengths some row has can name a prefix, which keeps a long imported name from costing a lookup per
			// character.
			var lengths = byName.Keys.Select(k => k.Length).Where(l => l > 0).Distinct().OrderBy(l => l).ToArray();
			var examples = new List<string>();
			var count = 0;
			var candidateIndices = new List<int>();
			foreach (var rom in byName.Keys) {
				candidateIndices.Clear();
				foreach (var length in lengths) {
					if (length > rom.Length) {
						break;
					}
					if (byName.TryGetValue(rom.Substring(0, length), out var indices)) {
						candidateIndices.AddRange(indices);
					}
				}
				candidateIndices.Sort();
				var candidates = candidateIndices.Select(i => rows[i]).ToList();
				var matched = DofRomMatcher.Match(candidates, rom);
				var silenced = DofRomMatcher.Candidates(candidates, rom).Where(r => matched.All(m => m.Device != r.Device)).ToList();
				if (silenced.Count == 0) {
					continue;
				}
				count++;
				if (examples.Count < 10) {
					examples.Add($"{rom} (device {string.Join(", ", silenced.Select(s => $"{s.Device} row {s.Rom}"))})");
				}
			}
			if (count > 0) {
				report.Info(DofReportTopic.RomMatching, $"{count} ROM names match a row on one device exactly and only a shorter row on another, which then stays dark for that ROM: {string.Join("; ", examples)}{(count > examples.Count ? ", ..." : string.Empty)}.");
			}
		}

		#endregion

		#region Writing

		/// <param name="replaced">A warning that only holds once the revision is active, see <see cref="Replaced"/>.</param>
		/// <param name="replacedAt">Where in the report it goes.</param>
		/// <param name="retained">
		/// The lease on the revision the configuration keeps files of, released once they are copied: the revision this one
		/// replaces is pruned once it is published.
		/// </param>
		/// <param name="expectedActive">
		/// The revision the configuration was made from, which must still be the active one: a configuration another Player
		/// or a Clear made active meanwhile isn't overwritten. Null for any.
		/// </param>
		private void Write(ConfigSet config, DofImportReport report, string replaced = null, int replacedAt = 0, CancellationToken cancellation = default,
			IDisposable retained = null, string expectedActive = null)
		{
			var revision = _store.CreateRevision();
			var published = false;
			var replacedEntry = -1;
			try {
				Directory.CreateDirectory(revision.ConfigDir);
				Directory.CreateDirectory(revision.TablesDir);
				foreach (var ini in config.Inis.Values) {
					Copy(ini, revision.ConfigDir);
				}
				string cabinetName = null;
				if (config.Cabinet != null) {
					cabinetName = Copy(config.Cabinet, revision.ConfigDir);
				}
				if (config.TableMappings != null) {
					Copy(config.TableMappings, revision.ConfigDir);
				}
				string shapesName = null;
				if (config.Shapes != null) {
					shapesName = Copy(config.Shapes, revision.ConfigDir);
					if (config.ShapesBitmap != null) {
						File.Copy(config.ShapesBitmap.Path, Path.Combine(revision.ConfigDir, Path.GetFileNameWithoutExtension(shapesName) + ".png"));
					}
				}
				foreach (var image in config.Images.Values) {
					Copy(image, revision.ConfigDir);
				}
				var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var pair in config.TableConfigs.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)) {
					var stem = DofRevision.SafeName(pair.Key);
					while (!used.Add(stem)) {
						stem += "_";
					}
					if (stem != pair.Key) {
						report.Info(DofReportTopic.Files, $"Table config {pair.Value.Name} is named {stem} in the player.");
					}
					File.Copy(pair.Value.Path, Path.Combine(revision.TablesDir, stem + ".xml"));
				}
				if (config.GlobalConfig != null) {
					var source = Path.Combine(revision.BasePath, DofRevision.SourceFolder);
					Directory.CreateDirectory(source);
					File.Copy(config.GlobalConfig.Path, Path.Combine(source, DofGlobalConfig.FileName));
				}
				retained?.Dispose();
				XDocument global;
				try {
					global = DofGlobalConfig.Build(config.GlobalConfig?.Xml, revision.ConfigDir, revision.TablesDir, cabinetName, shapesName);
				} catch (DofException e) {
					report.Error(e.Message);
					return;
				}
				DofXml.Save(global, revision.GlobalConfigFile);

				IReadOnlyList<DofRomRow> rows;
				if (ValidateWithLibdof) {
					rows = Validate(revision, config, report);
					if (rows == null) {
						return;
					}
					// What libdof uses, for the catalog: it skips files VPE reads (a device without colours, for one).
					revision.WriteLibdofRows(rows);
				} else {
					rows = config.Inis.SelectMany(p => p.Value.Ini.Roms.Select(r => new DofRomRow(p.Key, r))).ToList();
				}
				AnalyseRomMatching(rows, report);
				if (replaced != null) {
					replacedEntry = Math.Min(replacedAt, report.Entries.Count);
					report.InsertWarning(replacedEntry, DofReportTopic.Files, replaced);
				}
				File.WriteAllText(Path.Combine(revision.BasePath, DofRevision.ReportFile), report.Format(revision.Id));
				if (!string.IsNullOrEmpty(report.Origin)) {
					File.WriteAllText(Path.Combine(revision.BasePath, DofRevision.OriginFile), report.Origin, new UTF8Encoding(false));
				}
				if (!_store.Activate(revision, expectedActive, cancellation)) {
					report.Error(cancellation.IsCancellationRequested ? Stopped : ChangedMeanwhile);
					return;
				}
				published = true;
				report.Revision = revision.Id;
			} finally {
				if (!published) {
					// the previous configuration stays in use after all
					if (replacedEntry >= 0) {
						report.RemoveAt(replacedEntry);
					}
					_store.Discard(revision);
				}
			}
		}

		private static string Copy(ConfigFile file, string dir)
		{
			File.Copy(file.Path, Path.Combine(dir, file.Name));
			return file.Name;
		}

		/// <summary>
		/// Has libdof read the ini files of the revision, and compares its rows with VPE's reading. Returns libdof's rows,
		/// or null if the revision is rejected.
		/// </summary>
		private static IReadOnlyList<DofRomRow> Validate(DofRevision revision, ConfigSet config, DofImportReport report)
		{
			IReadOnlyList<DofRomRow> rows;
			try {
				rows = DofLibrary.RomNames(revision.BasePath);
			} catch (DofException e) {
				report.Error($"libdof could not read the configuration: {e.Message}");
				return null;
			}
			var expected = config.Inis.Sum(p => p.Value.Ini.Roms.Count);
			if (rows.Count == 0 && expected > 0) {
				report.Error("libdof found no table rows in the ini files.");
				return null;
			}
			if (config.Cabinet != null && !ValidateCabinet(revision, config.Cabinet, report)) {
				return null;
			}
			var devices = rows.Select(r => r.Device).Distinct().Count();
			report.Info(DofReportTopic.General, $"libdof reads {rows.Count} table rows for {devices} device{(devices == 1 ? string.Empty : "s")}.");
			foreach (var pair in config.Inis) {
				var read = rows.Count(r => r.Device == pair.Key);
				if (pair.Value.Ini.Roms.Count > 0 && read == 0) {
					report.Warning(DofReportTopic.General, $"libdof reads no table rows from {pair.Value.Name}; device {pair.Key} stays dark.");
				} else if (read != pair.Value.Ini.Roms.Count) {
					report.Info(DofReportTopic.General, $"libdof reads {read} of the {pair.Value.Ini.Roms.Count} table rows of {pair.Value.Name}.");
				}
			}
			return rows;
		}

		/// <summary>
		/// Has libdof read the controllers of the revision's cabinet config as a session will, and warns about each one it
		/// would skip. A type libdof does not support is reported by <see cref="AnalyseCabinet"/> already. Returns false if
		/// libdof cannot read the global config or the cabinet config, which would fail every session.
		/// </summary>
		private static bool ValidateCabinet(DofRevision revision, ConfigFile cabinet, DofImportReport report)
		{
			IReadOnlyList<DofCabinetController> controllers;
			try {
				controllers = DofLibrary.CabinetControllers(revision.BasePath);
			} catch (DofException e) {
				report.Error($"libdof could not read the configuration: {e.Message}");
				return false;
			}
			foreach (var controller in controllers) {
				if (controller.Loaded || !SupportedControllers.Contains(controller.Type)) {
					continue;
				}
				var name = string.IsNullOrEmpty(controller.Name) ? controller.Type : controller.Name;
				var reason = controller.Reason.TrimEnd('.');
				report.Warning(DofReportTopic.Unsupported, $"{cabinet.Name}: {name} is a {controller.Type} libdof can't read ({reason}); this controller definition is skipped.");
			}
			return true;
		}

		#endregion
	}
}
