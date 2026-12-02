// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;

namespace SIL.LCModel
{
	/// <summary>
	/// Thrown by a peer of a shared XML project when another peer's saved changes are missing from the
	/// shared commit log, so this peer cannot bring itself up to date. The peer cannot save again in this
	/// session; close and reopen the project to load the current data from the file.
	/// </summary>
	public class LcmReloadRequiredException : InvalidOperationException
	{
		/// <summary />
		public LcmReloadRequiredException(string message)
			: base(message)
		{
		}
	}
}
