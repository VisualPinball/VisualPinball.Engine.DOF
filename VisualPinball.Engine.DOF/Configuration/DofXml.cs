// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>The kinds of XML file a DOF configuration contains, by their root element.</summary>
	public enum DofXmlKind
	{
		Unknown,
		GlobalConfig,
		Cabinet,
		Table,
		TableMappings,
		Shapes,
	}

	/// <summary>Loads configuration XML without DTD processing, external resolution or unbounded entity expansion.</summary>
	public static class DofXml
	{
		/// <summary>Largest XML document read, in characters.</summary>
		public const long MaxCharacters = 64L * 1024 * 1024;

		/// <summary>
		/// Loads an XML file with its comments, so a file the import changes keeps the user's notes. What reads it skips them
		/// (<see cref="Text"/>, <see cref="Children"/>).
		/// </summary>
		public static XDocument Load(string path)
		{
			var settings = new XmlReaderSettings {
				DtdProcessing = DtdProcessing.Prohibit,
				XmlResolver = null,
				MaxCharactersInDocument = MaxCharacters,
				MaxCharactersFromEntities = 0,
			};
			XDocument document;
			using (var stream = File.OpenRead(path))
			using (var reader = XmlReader.Create(stream, settings)) {
				document = XDocument.Load(reader, LoadOptions.None);
			}
			// the file as tinyxml2 reads it: bytes, of which the markup is ASCII
			var bytes = File.ReadAllBytes(path);
			var xml = Bytes.GetString(bytes);
			var bom = xml.StartsWith(Utf8Bom, StringComparison.Ordinal);
			if (bom) {
				xml = xml.Substring(Utf8Bom.Length);
			}
			var startTags = new List<int>();
			var ambiguous = ScanMarkup(xml, startTags);
			// both read the same characters only in UTF-8, which tinyxml2 reads, and even then only where they find the same
			// elements
			var alike = IsUtf8AsDeclared(bytes, document.Declaration?.Encoding) && startTags.Count == document.Descendants().Count();
			if (ambiguous || !alike) {
				document.AddAnnotation(new AmbiguousWhitespace(xml, alike ? startTags : null));
			}
			return document;
		}

		// one character per byte
		private static readonly Encoding Bytes = Encoding.GetEncoding(28591);

		// Whether XmlReader read a file as the UTF-8 tinyxml2 reads: valid UTF-8 without a NUL, which rules out UTF-16 and
		// UTF-32 with or without a byte order mark, that declares UTF-8 or nothing, or ASCII where it is only that. Then a
		// character reference also stands for the same bytes to both.
		private static bool IsUtf8AsDeclared(byte[] bytes, string declared)
		{
			if (Array.IndexOf(bytes, (byte)0) >= 0) {
				return false;
			}
			try {
				StrictUtf8.GetCharCount(bytes);
			} catch (DecoderFallbackException) {
				return false;
			}
			var name = declared?.Trim().ToLowerInvariant();
			return string.IsNullOrEmpty(name) || name == "utf-8" || name == "utf8"
				|| (name == "us-ascii" || name == "ascii") && bytes.All(b => b < 0x80);
		}

		private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

		private static readonly string Utf8Bom = Bytes.GetString(new byte[] { 0xEF, 0xBB, 0xBF });

		/// <summary>
		/// Whether the text of a well-formed XML file has white space tinyxml2 reads differently from .NET: a character
		/// reference to white space in text (tinyxml2 keeps it as text, where it skips the same space written out), a tab
		/// or line break in an attribute value (.NET turns it into a space, tinyxml2 keeps it), or a line feed followed by a
		/// carriage return in text or a CDATA section (one line break to tinyxml2, two to .NET). Comments and processing
		/// instructions have none of them.
		/// </summary>
		internal static bool HasAmbiguousWhitespace(string xml) => ScanMarkup(xml, null);

		// HasAmbiguousWhitespace, and with a list, where all start tags are, in the order of their elements
		private static bool ScanMarkup(string xml, List<int> startTags)
		{
			var ambiguous = false;
			var i = 0;
			while (i < xml.Length && (!ambiguous || startTags != null)) {
				if (xml[i] == '&') {
					ambiguous |= WhitespaceReference.IsMatch(xml, i);
					i++;
				} else if (xml[i] != '<') {
					// tinyxml2 reads a line feed and a carriage return as one line break, .NET as two
					ambiguous |= xml[i] == '\n' && i + 1 < xml.Length && xml[i + 1] == '\r';
					i++;
				} else if (string.CompareOrdinal(xml, i, "<!--", 0, 4) == 0) {
					i = After(xml, i + 4, "-->");
				} else if (string.CompareOrdinal(xml, i, "<![CDATA[", 0, 9) == 0) {
					// tinyxml2 collapses a line feed and a carriage return in a CDATA section too
					var end = After(xml, i + 9, "]]>");
					ambiguous |= end - (i + 9) >= 2 && xml.IndexOf("\n\r", i + 9, end - (i + 9), StringComparison.Ordinal) >= 0;
					i = end;
				} else if (string.CompareOrdinal(xml, i, "<?", 0, 2) == 0) {
					i = After(xml, i + 2, "?>");
				} else {
					// a tag, up to its end outside of the quoted attribute values
					if (i + 1 < xml.Length && xml[i + 1] != '/') {
						startTags?.Add(i);
					}
					for (i++; i < xml.Length && xml[i] != '>'; i++) {
						if (xml[i] != '"' && xml[i] != '\'') {
							continue;
						}
						var quote = xml[i];
						for (i++; i < xml.Length && xml[i] != quote; i++) {
							ambiguous |= xml[i] == '\t' || xml[i] == '\r' || xml[i] == '\n';
						}
						if (i >= xml.Length) {
							break;
						}
					}
					i++;
				}
			}
			return ambiguous;
		}

		// where the text goes on after the end of what starts before from, such as a comment
		private static int After(string xml, int from, string end)
		{
			var at = xml.IndexOf(end, from, StringComparison.Ordinal);
			return at < 0 ? xml.Length : at + end.Length;
		}

		// a character reference to white space, where the text is
		private static readonly Regex WhitespaceReference = new Regex("\\G&#(0*(9|10|13|32)|[xX]0*(9|[aAdD]|20));", RegexOptions.CultureInvariant);

		// the file's bytes, where its start tags are, in the order of their elements (null where they don't match the
		// document's), and the elements in that order
		private sealed class AmbiguousWhitespace
		{
			public readonly string Xml;
			public readonly List<int> StartTags;
			private Dictionary<XElement, int> _order;

			public AmbiguousWhitespace(string xml, List<int> startTags)
			{
				Xml = xml;
				StartTags = startTags;
			}

			// where an element's start tag is in the file, by its place among the document's elements; -1 if not found
			public int StartTagOf(XElement element)
			{
				if (StartTags == null) {
					return -1;
				}
				if (_order == null) {
					var order = new Dictionary<XElement, int>();
					foreach (var e in element.Document.Descendants()) {
						order[e] = order.Count;
					}
					_order = order;
				}
				return _order.TryGetValue(element, out var index) && index < StartTags.Count ? StartTags[index] : -1;
			}
		}

		/// <summary>
		/// Whether an element of a loaded file (<see cref="Load"/>) starts with a space written as a character reference that
		/// tinyxml2 keeps as a text of its own, which <c>GetText</c> then reads: in white space before its first comment-free
		/// markup, such as <c>&lt;!-- note --&gt;&amp;#32;&lt;![CDATA[1]]&gt;</c>. A space written out there tinyxml2 skips,
		/// and one before text is part of that text. The element's start tag is found in the file's text by the element's
		/// place in the document; in a file tinyxml2 reads differently, which VPE doesn't change, a first text of white space
		/// counts as one, so what shows a board's status rather warns.
		/// </summary>
		internal static bool StartsWithReferencedSpace(XElement element, bool whenUnsure = true)
		{
			var file = element.Document?.Annotation<AmbiguousWhitespace>();
			if (file == null) {
				return false;
			}
			var xml = file.Xml;
			var at = file.StartTagOf(element) + 1;
			// as bytes, as the file has it
			var name = Bytes.GetString(Encoding.UTF8.GetBytes(LiteralQualifiedName(element)));
			if (at < 1 || at + name.Length > xml.Length || string.CompareOrdinal(xml, at, name, 0, name.Length) != 0) {
				// a file read differently (StartTags null), which nothing changes: one that may, so a status rather warns,
				// unless the caller would rather not
				var first = element.Nodes().FirstOrDefault(n => !(n is XComment));
				return whenUnsure && first is XText space && !(space is XCData) && space.Value.All(IsCSpace);
			}
			// past the start tag, outside of quoted attribute values
			var i = at;
			for (; i < xml.Length && xml[i] != '>'; i++) {
				if (xml[i] == '"' || xml[i] == '\'') {
					var quote = xml[i];
					for (i++; i < xml.Length && xml[i] != quote; i++) { }
				}
			}
			if (i >= xml.Length || xml[i - 1] == '/') {
				return false;
			}
			var referenced = false;
			for (i++; i < xml.Length;) {
				if (IsCSpace(xml[i])) {
					i++;
				} else if (xml[i] == '&' && WhitespaceReference.IsMatch(xml, i)) {
					referenced = true;
					i = xml.IndexOf(';', i) + 1;
				} else if (string.CompareOrdinal(xml, i, "<!--", 0, 4) == 0) {
					// a comment ends a text: what comes before it is one of its own
					if (referenced) {
						return true;
					}
					i = After(xml, i + 4, "-->");
				} else {
					// other markup ends a text of only white space, which it was; anything else is the start of a text
					return referenced && xml[i] == '<';
				}
			}
			return referenced;
		}

		/// <summary>
		/// Whether tinyxml2 may read a loaded file (<see cref="Load"/>) differently from the parsed document: where it has white
		/// space written as a character reference, such as <c>&amp;#32;</c>, which tinyxml2 reads as text where it skips the
		/// same space written out, or a tab or line break in an attribute, which .NET turns into a space; or where it isn't
		/// the UTF-8 tinyxml2 reads, as declared, or its bytes have other elements than the document.
		/// </summary>
		internal static bool HasAmbiguousWhitespace(XDocument document) => document?.Annotation<AmbiguousWhitespace>() != null;

		public static DofXmlKind KindOf(XDocument document)
		{
			switch (document.Root?.Name.LocalName) {
				case "GlobalConfig": return DofXmlKind.GlobalConfig;
				case "Cabinet": return DofXmlKind.Cabinet;
				case "Table": return DofXmlKind.Table;
				case "TableNameMappings": return DofXmlKind.TableMappings;
				case "ShapeDefinitions": return DofXmlKind.Shapes;
				default: return DofXmlKind.Unknown;
			}
		}

		/// <summary>The trimmed text of a child element (<see cref="FirstChild"/>), or null.</summary>
		internal static string Value(XElement parent, string name)
		{
			var element = FirstChild(parent, name);
			return element == null ? null : element.Value.Trim();
		}

		// an element's name as written in the file, with its prefix
		private static string LiteralQualifiedName(XElement element)
		{
			var prefix = element.GetPrefixOfNamespace(element.Name.Namespace);
			return string.IsNullOrEmpty(prefix) ? element.Name.LocalName : prefix + ":" + element.Name.LocalName;
		}

		/// <summary>
		/// An element's name as libdof's XML parser (tinyxml2) sees it: as written, with its prefix if it has one. A default
		/// namespace (<c>xmlns="..."</c>) does not change it, so libdof reads such a file like one without.
		/// </summary>
		public static string LiteralName(XElement element)
		{
			var ns = element.Name.Namespace;
			if (ns == XNamespace.None) {
				return element.Name.LocalName;
			}
			var prefix = element.GetPrefixOfNamespace(ns);
			return string.IsNullOrEmpty(prefix) ? element.Name.LocalName : prefix + ":" + element.Name.LocalName;
		}

		/// <summary>The child elements with a name as libdof matches it (<see cref="LiteralName"/>).</summary>
		public static IEnumerable<XElement> Children(XElement parent, string name)
			=> parent == null ? Enumerable.Empty<XElement>() : parent.Elements().Where(e => LiteralName(e) == name);

		/// <summary>The first child element with a name as libdof matches it (tinyxml2's <c>FirstChildElement</c>), or null.</summary>
		public static XElement FirstChild(XElement parent, string name) => Children(parent, name).FirstOrDefault();

		/// <summary>
		/// An element's text as libdof reads it (tinyxml2's <c>GetText</c>): the first child that is not a comment, if it
		/// is text, as written; otherwise null. tinyxml2 keeps no text that is only the white space C's isspace sees, so
		/// neither does this; a non-breaking space is text to it.
		/// </summary>
		public static string Text(XElement element)
		{
			foreach (var node in element?.Nodes() ?? Enumerable.Empty<XNode>()) {
				if (node is XComment || (node is XText space && !(node is XCData) && space.Value.All(IsCSpace))) {
					continue;
				}
				return node is XText text ? text.Value : null;
			}
			return null;
		}

		/// <summary>
		/// The child element that holds a cabinet controller's serial port, as libdof's loader reads it, or null if the
		/// controller type has none: <c>ComPort</c> for PinControl and PinOne, <c>ComPortName</c> for the Teensy and Wemos
		/// strip controllers.
		/// </summary>
		internal static string SerialPortElement(string controllerType)
		{
			switch (controllerType) {
				case "PinControl":
				case "PinOne":
					return "ComPort";
				case "TeensyStripController":
				case "WemosD1MPStripController":
					return "ComPortName";
				default:
					return null;
			}
		}

		/// <summary>
		/// The name a cabinet controller gives itself, read as libdof's <c>FromXml</c> of its type reads it, or null when
		/// it gives none and libdof names it itself (after its number or type). The pac boards, FT245R boards and the
		/// null controller take only a <c>Name</c> attribute; a LedWiz only a <c>Name</c> element; the others the
		/// attribute if there is one, else the element. The name is as written; an empty one is none.
		/// </summary>
		public static string ControllerName(XElement controller)
		{
			string name;
			switch (LiteralName(controller)) {
				case "NullOutputController":
				case "FT245RBitbangController":
				case "PacDrive":
				case "PacLed64":
				case "PacUIO":
					name = controller.Attribute("Name")?.Value;
					break;
				case "LedWiz":
					name = Text(FirstChild(controller, "Name"));
					break;
				default:
					var attribute = controller.Attribute("Name");
					name = attribute != null ? attribute.Value : Text(FirstChild(controller, "Name"));
					break;
			}
			return string.IsNullOrEmpty(name) ? null : name;
		}

		/// <summary>The serial port a cabinet controller names, or null (none, or PinOne on HID).</summary>
		internal static string SerialPortOf(XElement controller)
		{
			var type = LiteralName(controller);
			var element = SerialPortElement(type);
			var port = element == null ? null : Value(controller, element);
			if (string.IsNullOrEmpty(port) || (type == "PinOne" && port == "HID")) {
				return null;
			}
			return port;
		}

		/// <summary>
		/// Whether a cabinet lets DOF set up the boards it finds itself, as libdof decides it (<c>Cabinet::FromXml</c>): when
		/// its <c>AutoConfigEnabled</c> is missing or has no text. Otherwise only the text <c>true</c>, in any case and without
		/// surrounding spaces, turns it on: <c>1</c>, <c> true </c> or an empty CDATA section turn it off.
		/// </summary>
		public static bool AutoConfigEnabled(XElement cabinet)
		{
			// a space written as a reference first is text to tinyxml2, which then isn't "true"; where VPE can't tell it from
			// one written out, it goes by what it reads
			var element = FirstChild(cabinet, "AutoConfigEnabled");
			if (element != null && StartsWithReferencedSpace(element, false)) {
				return false;
			}
			var text = Text(element);
			if (text == null) {
				return true;
			}
			const string True = "true";
			if (text.Length != True.Length) {
				return false;
			}
			for (var i = 0; i < True.Length; i++) {
				// ASCII letters only, as libdof's ToLower
				var c = text[i];
				if (c >= 'A' && c <= 'Z') {
					c = (char)(c + ('a' - 'A'));
				}
				if (c != True[i]) {
					return false;
				}
			}
			return true;
		}

		/// <summary>
		/// A board's <c>Number</c> as the player's libdof reads it (VPE's <c>StringExtensions::TryParseInt</c>): the whole text,
		/// without the white space around it, is a decimal number, with a sign; -1 for none. libdof doesn't load a board whose
		/// number is no whole number, such as <c>1old</c> or <c>2.5</c>.
		/// </summary>
		internal static int ElementNumber(string text) => TryParseInt(text, out var number) ? number : -1;

		/// <summary>Whether a text is a whole number as libdof's <c>StringExtensions::TryParseInt</c> reads one, negative ones too.</summary>
		private static bool IsWholeNumber(string text) => TryParseInt(text, out _);

		// as libdof's StringExtensions::TryParseInt: the whole text without the white space around it, with one sign at most
		private static bool TryParseInt(string text, out int number)
		{
			number = 0;
			var s = TrimCSpace(text);
			if (s.Length == 0) {
				return false;
			}
			if (s[0] == '+') {
				if (s.Length == 1 || s[1] == '+' || s[1] == '-') {
					return false;
				}
				s = s.Substring(1);
			}
			return int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
		}

		/// <summary>
		/// A Pac board's <c>Id</c> as the player's libdof reads it (VPE's <c>StringExtensions::TryParseXmlInt</c>): as
		/// <see cref="ElementNumber"/>, or hexadecimal after <c>0x</c> or <c>0X</c>, as tinyxml2 reads an int attribute; -1 for
		/// none.
		/// </summary>
		internal static int AttributeNumber(string text)
		{
			var s = TrimCSpace(text);
			if (s.Length > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) {
				// as an unsigned number, which libdof then takes as an int
				return uint.TryParse(s.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) ? unchecked((int)hex) : -1;
			}
			return ElementNumber(s);
		}

		/// <summary>
		/// A number as libdof reads what VPE's patch leaves to <c>std::stoi</c>, such as a LedWiz equivalent's
		/// <c>LedWizNumber</c> and output numbers: decimal, after leading white space, with a sign, up to the first other
		/// character; -1 for none.
		/// </summary>
		internal static int StoiNumber(string text) => Stoi(text, out var number) ? number : -1;

		/// <summary>Whether <c>std::stoi</c> reads a number from a text (<see cref="StoiNumber"/>) rather than throwing.</summary>
		internal static bool Stoi(string text, out int number)
		{
			number = 0;
			if (text == null) {
				return false;
			}
			var i = 0;
			while (i < text.Length && IsCSpace(text[i])) i++;
			var start = i;
			if (i < text.Length && (text[i] == '+' || text[i] == '-')) i++;
			var digits = i;
			while (i < text.Length && text[i] >= '0' && text[i] <= '9') i++;
			return i > digits && int.TryParse(text.Substring(start, i - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
		}

		/// <summary>
		/// Whether libdof loads a LedWiz equivalent (<c>LedWizEquivalentOutput::FromXml</c>): it drops one where an output's
		/// number is there but no number to <c>std::stoi</c>.
		/// </summary>
		/// <summary>
		/// The device a LedWiz equivalent stands for, as libdof reads its number (<c>std::stoi</c>); -1 where it reads none,
		/// such as a space written as a reference first.
		/// </summary>
		internal static int EquivalentDevice(XElement equivalent)
		{
			var number = FirstChild(equivalent, "LedWizNumber");
			return number == null || StartsWithReferencedSpace(number) ? -1 : StoiNumber(Text(number));
		}

		internal static bool LoadsEquivalent(XElement equivalent)
		{
			// a number that starts with a space libdof reads as its text (StartsWithReferencedSpace) is none to std::stoi
			return (FirstChild(equivalent, "Outputs")?.Elements() ?? Enumerable.Empty<XElement>())
				.Where(o => LiteralName(o) == "LedWizEquivalentOutput")
				.Select(o => FirstChild(o, "LedWizEquivalentOutputNumber"))
				.All(n => n == null || (!StartsWithReferencedSpace(n) && (!(Text(n) is string text) || Stoi(text, out _))));
		}

		// without the white space C's isspace sees around it, as libdof's Trim
		private static string TrimCSpace(string text)
		{
			if (text == null) {
				return string.Empty;
			}
			var start = 0;
			var end = text.Length;
			while (start < end && IsCSpace(text[start])) start++;
			while (end > start && IsCSpace(text[end - 1])) end--;
			return text.Substring(start, end - start);
		}

		private static bool IsCSpace(char c) => c == ' ' || (c >= '\t' && c <= '\r');

		/// <summary>
		/// The number libdof tells a cabinet controller apart from the others of its type by, as it reads it: a Pac board's
		/// <c>Id</c> attribute, the others' <c>Number</c> element; -1 for none.
		/// </summary>
		internal static int BoardNumber(XElement controller)
			=> LiteralName(controller).StartsWith("Pac", StringComparison.Ordinal)
				? AttributeNumber(controller.Attribute("Id")?.Value)
				: ElementNumber(Text(FirstChild(controller, "Number")));

		/// <summary>
		/// The name libdof gives a cabinet controller, which its outputs are named after: its own (<see cref="ControllerName"/>),
		/// or the one libdof gives it after its type and number, such as <c>LedWiz 01</c> or <c>PacLed64 2</c>.
		/// </summary>
		internal static string BoardName(XElement controller)
		{
			// libdof gives a LedWiz named with white space only, as C's isspace sees it, its default name too; another board
			// only an empty one
			var name = ControllerName(controller);
			return name == null || LiteralName(controller) == "LedWiz" && name.All(IsCSpace) ? DefaultBoardName(controller) : name;
		}

		/// <summary>
		/// The name libdof gives a cabinet controller of its type and number, such as <c>LedWiz 01</c>, when the cabinet doesn't
		/// name it, and gives a board its own setup sets up.
		/// </summary>
		internal static string DefaultBoardName(XElement controller)
		{
			var type = LiteralName(controller);
			var number = BoardNumber(controller);
			var two = number.ToString("00", CultureInfo.InvariantCulture);
			var one = number.ToString(CultureInfo.InvariantCulture);
			switch (type) {
				case "LedWiz": return number < 0 ? type : "LedWiz " + two;
				case "Pinscape": return number < 0 ? type : "Pinscape Controller " + two;
				case "PinscapePico": return number < 0 ? type : "PinscapePico " + two;
				case "DudesCab": return number < 0 ? type : "DudesCab Controller " + two;
				case "PacLed64": return number < 0 ? type : "PacLed64 " + one;
				case "PacUIO": return number < 0 ? type : "PacUIO " + one;
				case "PinOne": return number < 0 ? type : "PinOne Controller " + two;
				case "UMXController": return number < 0 ? type : "UMX Controller " + two;
				default: return type;
			}
		}

		/// <summary>
		/// The outputs a cabinet's toys use, by their output names (<c>OutputName</c>, <c>OutputNameRed</c>, ...), such as
		/// <c>LedWiz 01.05</c> or <c>LedWiz 01\LedWiz 01.05</c>, each with the toy.
		/// </summary>
		internal static IEnumerable<(XElement Toy, string Output)> ToyOutputs(XElement cabinet)
		{
			foreach (var toy in FirstChild(cabinet, "Toys")?.Elements() ?? Enumerable.Empty<XElement>()) {
				foreach (var element in toy.DescendantsAndSelf().Where(e => !e.HasElements && e.Name.LocalName.StartsWith("OutputName", StringComparison.Ordinal))) {
					yield return (toy, element.Value.Trim());
				}
			}
		}

		/// <summary>
		/// Whether an output name is one of a board's, by the board's name, as libdof finds it: <c>name.NN</c>, <c>name\...</c>
		/// or <c>name/...</c>.
		/// </summary>
		/// <summary>
		/// The board an output name of a toy finds an output on, as libdof finds it (<c>CabinetOutputList::GetByName</c>): a
		/// board's name in front, before a slash or backslash, only says where to look, and the output is the board's name
		/// and its number after it. Null for none.
		/// </summary>
		internal static string OutputBoard(string output, IReadOnlyList<string> boards)
		{
			if (output == null) {
				return null;
			}
			// libdof's StringExtensions::Split drops empty parts
			var parts = output.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
			string name;
			if (parts.Length != 2) {
				name = output;
			} else if (boards.Contains(parts[0])) {
				name = parts[1];
			} else {
				return null;
			}
			var dot = name.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
			if (dot.Length == 2 && boards.Contains(dot[0]) && IsWholeNumber(dot[1])) {
				return dot[0];
			}
			// by the names of the boards' outputs, which are the board's name and the number
			return boards.FirstOrDefault(b => name.StartsWith(b + ".", StringComparison.Ordinal) && IsWholeNumber(name.Substring(b.Length + 1)));
		}

		/// <summary>
		/// What a cabinet's toys name to find what they drive, each with the toy, as libdof reads it (<see cref="Text"/>): their
		/// output names (<c>OutputName</c>, <c>OutputNameRed</c>, ...) and controllers (an LED strip's
		/// <c>OutputControllerName</c>).
		/// </summary>
		internal static IEnumerable<(XElement Toy, string Value)> ToyReferences(XElement cabinet)
		{
			foreach (var toy in FirstChild(cabinet, "Toys")?.Elements() ?? Enumerable.Empty<XElement>()) {
				foreach (var element in toy.Descendants().Where(e => e.Name.LocalName.StartsWith("OutputName", StringComparison.Ordinal)
					|| e.Name.LocalName == "OutputControllerName")) {
					var text = Text(element);
					if (text != null) {
						yield return (toy, text);
					}
				}
			}
		}

		/// <summary>
		/// Whether a toy's reference (<see cref="ToyReferences"/>) may be to a board, as libdof finds what it names
		/// (<c>CabinetOutputList::GetByName</c>), which takes the whole name first: the board itself, one of its outputs by
		/// number (<c>name.NN</c>) or behind it (<c>name\...</c>, <c>name/...</c>), also where the board's name has a slash,
		/// or, in any part around a <c>\</c> or <c>/</c>, the board or one of its outputs by number.
		/// </summary>
		internal static bool References(string value, string board)
		{
			if (value == null) {
				return false;
			}
			if (value == board || value.StartsWith(board + "\\", StringComparison.Ordinal) || value.StartsWith(board + "/", StringComparison.Ordinal)
				|| (value.StartsWith(board + ".", StringComparison.Ordinal) && IsWholeNumber(value.Substring(board.Length + 1)))) {
				return true;
			}
			foreach (var part in value.Split('\\', '/')) {
				if (part == board || (part.StartsWith(board + ".", StringComparison.Ordinal) && IsWholeNumber(part.Substring(board.Length + 1)))) {
					return true;
				}
			}
			return false;
		}

		internal static void Save(XDocument document, string path)
		{
			var settings = new XmlWriterSettings { Indent = true, IndentChars = "\t", Encoding = new System.Text.UTF8Encoding(false) };
			var temp = path + ".tmp";
			using (var writer = XmlWriter.Create(temp, settings)) {
				document.Save(writer);
			}
			if (File.Exists(path)) {
				File.Delete(path);
			}
			File.Move(temp, path);
		}

		internal static Exception Describe(string fileName, Exception e)
		{
			return new FormatException($"{fileName} is not valid XML: {e.Message}", e);
		}
	}
}
