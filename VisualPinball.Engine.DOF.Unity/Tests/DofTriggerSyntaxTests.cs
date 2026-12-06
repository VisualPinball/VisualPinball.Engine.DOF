// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Linq;
using NUnit.Framework;
using VisualPinball.Engine.DOF.Player;
using VisualPinball.Plugins;

namespace VisualPinball.Engine.DOF.Unity.Tests
{
	/// <summary>How a DOF setting reads into rules the Player edits, and back.</summary>
	public class DofTriggerSyntaxTests
	{
		private const string Strip = "S7 White f100 AL0 AT0 AW100 AH15 L1/S20 Yellow AL0 AT0 AW100 AH15 L2/W47 Green f200 AL0 AT0 AW100 AH15 L4"
			+ "/S12 Red M50 MAX50 AH80 ADU AS300 L1/W57 Red AT70 AH30 ADD AS300/S1|S2|S13 Red M50/W16 Green L0 APCYellow AL0 AW100 AT85 AH15"
			+ "/S30 Green AT0 AH15 AL0 AW100 ASDL ASS200 BLINK 490 BPW15 F50 L-19";

		[Test]
		public void ReadsWhatEachPartSays()
		{
			var parse = DofTriggerSyntax.Parse(Strip);
			Assert.That(parse.Problem, Is.Empty);
			var rules = parse.Rules;
			Assert.That(rules, Has.Count.EqualTo(8));

			Assert.That((rules[0].Sources.Single(), rules[0].Color, rules[0].FadeIn, rules[0].FadeOut, rules[0].AreaHeight, rules[0].Layer),
				Is.EqualTo(("S7", "White", 100, 100, 15, (int?)1)));
			Assert.That((rules[3].MinDuration, rules[3].MaxDuration, rules[3].AreaTop, rules[3].AreaHeight, rules[3].Move, rules[3].MoveSpeed),
				Is.EqualTo((50, 50, 0, 80, PluginTriggerMove.Up, 300)));
			Assert.That((rules[4].Sources.Single(), rules[4].AreaTop, rules[4].Move, rules[4].Layer), Is.EqualTo(("W57", 70, PluginTriggerMove.Down, (int?)null)),
				"ADD moves down, it is no colour");
			Assert.That(rules[5].Sources, Is.EqualTo(new[] { "S1", "S2", "S13" }));
			Assert.That((rules[6].Kept, rules[6].Layer), Is.EqualTo(("APCYellow", (int?)0)), "what the rule has no field for is kept");
			var blink = rules[7];
			Assert.That((blink.Blink, blink.BlinkInterval, blink.BlinkOn, blink.Move, blink.MoveSpeed, blink.Layer),
				Is.EqualTo((PluginTriggerBlink.WhileOn, 490, 15, PluginTriggerMove.Left, 200, (int?)-19)));
		}

		[Test]
		public void WritesWhatDidntChangeAsItWas()
		{
			var rules = DofTriggerSyntax.Parse(Strip).Rules.Select(r => r.Clone()).ToList();
			Assert.That(DofTriggerSyntax.Format(rules), Is.EqualTo(Strip));

			// moved and one changed: the others as written, the changed one anew
			rules[3].Color = "Blue";
			var moved = rules[0];
			rules.RemoveAt(0);
			rules.Add(moved);
			var parts = DofTriggerSyntax.Format(rules).Split('/');
			Assert.That(parts[2], Is.EqualTo("S12 Blue M50 MAX50 AH80 ADU AS300 L1"));
			Assert.That(parts.Last(), Is.EqualTo("S7 White f100 AL0 AT0 AW100 AH15 L1"));
			Assert.That(DofTriggerSyntax.Parse(parts[2]).Rules.Single().SameAs(rules[2]), Is.True);
		}

		[Test]
		public void BlinksAsLibdofReadsThem()
		{
			Rule("S1 Blink 500", r => Assert.That((r.Blink, r.BlinkInterval, r.Duration), Is.EqualTo((PluginTriggerBlink.WhileOn, 500, 0))));
			Rule("S1 500 Blink", r => Assert.That((r.Blink, r.BlinkInterval, r.Duration), Is.EqualTo((PluginTriggerBlink.WhileOn, 1000, 500))),
				"a time before Blink is how long it is on");
			Rule("S1 500 3", r => Assert.That((r.Blink, r.BlinkCount, r.Duration), Is.EqualTo((PluginTriggerBlink.Count, 3, 500))));
			Rule("B", r => Assert.That((r.Always, r.Blink), Is.EqualTo((true, PluginTriggerBlink.WhileOn))));
			Rule("ON Red", r => Assert.That((r.Always, r.Color), Is.EqualTo((true, "Red"))));
			Rule("S2 I24", r => Assert.That(r.Strength, Is.EqualTo(127)));
			Rule("S2 I#80", r => Assert.That(r.Strength, Is.EqualTo(128)));
			Rule("(S1 and not L5) Red 300", r => Assert.That((r.Condition, r.Color, r.Duration), Is.EqualTo(("(S1 and not L5)", "Red", 300))));
			Rule("S2 @strblft@ 300 L11", r => Assert.That((r.Kept, r.Duration), Is.EqualTo(("@strblft@", 300))), "a variable is kept");
		}

		[Test]
		public void WritesNewRules()
		{
			var rule = new PluginTriggerRule { Sources = { "S12" }, Color = "Red", Duration = 300, FadeIn = 50, FadeOut = 50, Area = true, AreaTop = 20, AreaHeight = 80,
				Move = PluginTriggerMove.Up, MoveSpeed = 250 };
			Assert.That(DofTriggerSyntax.Format(rule), Is.EqualTo("S12 Red 300 F50 AT20 AH80 ADU AS250"));
			Assert.That(DofTriggerSyntax.Parse(DofTriggerSyntax.Format(rule)).Rules.Single().SameAs(rule), Is.True);

			rule = new PluginTriggerRule { Sources = { "W25", "L3" }, Blink = PluginTriggerBlink.Count, Duration = 600, BlinkCount = 3, Strength = 127, Delay = 100 };
			Assert.That(DofTriggerSyntax.Format(rule), Is.EqualTo("W25|L3 600 3 W100 I24"));
			rule = new PluginTriggerRule { Sources = { "S1" }, Blink = PluginTriggerBlink.WhileOn, BlinkInterval = 300, BlinkOn = 25, FadeIn = 20 };
			Assert.That(DofTriggerSyntax.Format(rule), Is.EqualTo("S1 Blink 300 BPW25 FU20"));
			Assert.That(DofTriggerSyntax.Format(new PluginTriggerRule()), Is.Empty, "nothing fires it");
		}

		[Test]
		public void ChangedRulesStayAsLibdofReadThem()
		{
			// all of a strip still names an area once something else of it changes, or libdof takes the column for no strip's
			var whole = DofTriggerSyntax.Parse("S12 Red AW100").Rules.Single();
			Assert.That(whole.Area, Is.True);
			whole.Sources[0] = "S13";
			Assert.That(DofTriggerSyntax.Format(whole), Is.EqualTo("S13 Red AW100"));
			Assert.That(DofTriggerSyntax.Format(new PluginTriggerRule { Sources = { "L5" }, Color = "Blue", Area = true }), Is.EqualTo("L5 Blue AW100"));
			Assert.That(DofTriggerSyntax.Format(new PluginTriggerRule { Sources = { "L5" }, Color = "Blue", Area = true, AreaTop = 50, AreaHeight = 50 }),
				Is.EqualTo("L5 Blue AT50 AH50"), "an area of its own needs nothing more");
			Assert.That(DofTriggerSyntax.Parse("S1 Red SHP0001").Rules.Single().Area, Is.True, "a shape is drawn on an area");

			// libdof turns the count into blinks of a time before Blink makes it blink while on
			var blink = DofTriggerSyntax.Parse("S1 500 3 BLINK").Rules.Single();
			Assert.That((blink.Blink, blink.Duration, blink.BlinkInterval), Is.EqualTo((PluginTriggerBlink.WhileOn, 0, 1000)));
			blink.Delay = 100;
			Assert.That(DofTriggerSyntax.Parse(DofTriggerSyntax.Format(blink)).Rules.Single().SameAs(blink), Is.True);

			// a crossing in milliseconds is a speed from 10 up
			var slow = DofTriggerSyntax.Parse("S1 Red ADU ASS20000MS").Rules.Single();
			Assert.That(slow.MoveSpeed, Is.EqualTo(10));
			var fast = DofTriggerSyntax.Parse("S1 Red ADU ASS5MS").Rules.Single();
			Assert.That(fast.MoveSpeed, Is.EqualTo(20000));
			fast.Delay = 10;
			Assert.That(DofTriggerSyntax.Parse(DofTriggerSyntax.Format(fast)).Rules.Single().MoveSpeed, Is.EqualTo(20000), "faster than AS takes");
			Assert.That(DofTriggerSyntax.Parse("S1 Red ADU ASS-5MS").Rules.Single().MoveSpeed, Is.EqualTo(10), "a negative time is the least speed, as libdof takes it");
		}

		[Test]
		public void SaysWhatItCantRead()
		{
			var parse = DofTriggerSyntax.Parse("S1 Red/!S2/S3 1 2 3/X4/(S1 Red/S5");
			Assert.That(parse.Rules.Select(r => r.Original), Is.EqualTo(new[] { "S1 Red" }));
			Assert.That(parse.Problem, Does.Contain("\"!S2\"").And.Contain("more than two numbers").And.Contain("\"X4\"").And.Contain("brackets"));
			Assert.That(DofTriggerSyntax.Parse("0/OFF").Problem, Is.Empty, "parts fixed off are nothing");
		}

		[Test]
		public void ListsWhatTheConfigurationUsesWithTheGamesOutputs()
		{
			var named = new[] {
				new PluginGameOutput("S12", "Shield Motor") { Kind = PluginGameOutputKind.Coil },
				new PluginGameOutput("L45", "Shoot Again") { Kind = PluginGameOutputKind.Lamp },
			};
			var outputs = DofPluginFactory.WithConfigured(named, new[] { "s12", "W30", "E101", "L7", "$named" });
			Assert.That(outputs.Select(o => o.Trigger), Is.EqualTo(new[] { "S12", "L45", "L7", "W30", "E101" }),
				"the game's first, then what only the configuration names, coils, lamps, switches and events, without names of its own");
			Assert.That(outputs.Select(o => o.Configured), Is.EqualTo(new[] { true, false, true, true, true }));
			Assert.That(outputs.Select(o => o.Present), Is.EqualTo(new[] { true, true, false, true, true }),
				"missing where the game lists others of the kind: not a switch or event it lists none of, which the table may fire itself");
			Assert.That(outputs.Select(o => o.Listed), Is.EqualTo(new[] { true, true, false, false, false }), "the game's, not those only the configuration uses");
			Assert.That(outputs.Select(o => o.Kind).Skip(2), Is.EqualTo(new[] { PluginGameOutputKind.Lamp, PluginGameOutputKind.Switch, PluginGameOutputKind.Other }));
			Assert.That(DofPluginFactory.WithConfigured(System.Array.Empty<PluginGameOutput>(), new[] { "S1" }).Single().Present, Is.True,
				"a game that lists nothing may have it");
		}

		private static void Rule(string part, System.Action<PluginTriggerRule> check, string message = null)
		{
			var parse = DofTriggerSyntax.Parse(part);
			Assert.That(parse.Problem, Is.Empty, message ?? part);
			check(parse.Rules.Single());
			Assert.That(DofTriggerSyntax.Format(parse.Rules), Is.EqualTo(part), "written as it was");
		}
	}
}
