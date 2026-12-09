// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Xml.Linq;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>
	/// What leaving the boards to DOF makes of a cabinet file (see <see cref="DofImporter.LeaveBoardsToDof"/>): the boards it
	/// no longer names because DOF sets them up itself, and what it keeps.
	/// </summary>
	public sealed class DofBoardHandover
	{
		/// <summary>Nothing changes.</summary>
		public static readonly DofBoardHandover None = new DofBoardHandover(Array.Empty<string>(), false, false, Array.Empty<string>(), null);

		/// <summary>The boards DOF sets up itself instead, by the names libdof gives them, such as <c>LedWiz 01</c>.</summary>
		public IReadOnlyList<string> Boards { get; }

		/// <summary>Whether DOF's own setup is turned on, which the cabinet file turned off.</summary>
		public bool TurnsOnAutoConfig { get; }

		/// <summary>Whether nothing is left that only a cabinet file sets up, so the configuration keeps none.</summary>
		public bool RemovesCabinet { get; }

		/// <summary>The boards the cabinet file still sets up, such as an LED strip controller.</summary>
		public IReadOnlyList<string> KeptBoards { get; }

		/// <summary>
		/// The boards the cabinet file names that VPE then connects to their ini files, as DOF does for the boards it sets up
		/// itself; known where the plan is for a whole revision.
		/// </summary>
		public IReadOnlyList<string> ConnectedBoards { get; private set; } = Array.Empty<string>();

		/// <summary>The same boards by their type and number (0 for none), as the catalog lists them.</summary>
		public IReadOnlyList<(string Type, int Number)> ConnectedUnits { get; private set; } = Array.Empty<(string, int)>();

		/// <summary>Whether anything changes in what DOF sets up itself, which <see cref="ConnectedBoards"/> leaves out.</summary>
		public bool Changes => Boards.Count > 0 || TurnsOnAutoConfig || RemovesCabinet;

		/// <summary>The cabinet file as it becomes; null when nothing changes.</summary>
		internal XDocument Cabinet { get; }

		/// <summary>The same, but the configuration keeps the cabinet file, even with nothing left in it.</summary>
		internal DofBoardHandover KeepingTheCabinet() => new DofBoardHandover(Boards, TurnsOnAutoConfig, false, KeptBoards, Cabinet);

		/// <summary>The same, with the boards VPE then connects.</summary>
		internal DofBoardHandover Connecting(IReadOnlyList<string> boards, IReadOnlyList<(string Type, int Number)> units)
			=> new DofBoardHandover(Boards, TurnsOnAutoConfig, RemovesCabinet, KeptBoards, Cabinet) { ConnectedBoards = boards, ConnectedUnits = units };

		internal DofBoardHandover(IReadOnlyList<string> boards, bool turnsOnAutoConfig, bool removesCabinet, IReadOnlyList<string> keptBoards, XDocument cabinet)
		{
			Boards = boards;
			TurnsOnAutoConfig = turnsOnAutoConfig;
			RemovesCabinet = removesCabinet;
			KeptBoards = keptBoards;
			Cabinet = cabinet;
		}
	}
}
