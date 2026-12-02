// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;

namespace SIL.LCModel
{
	/// <summary>
	/// Thrown by a peer of a shared XML project when its save does not fit in the shared commit log.
	/// Nothing from the failed save was published; the changes stay unsaved in this peer, and a later
	/// save can succeed once the other peers have saved and the log has room. When
	/// <see cref="RecordLargerThanLog"/> is true the save can never fit, however much the log is emptied.
	/// </summary>
	public class LcmCommitLogFullException : InvalidOperationException
	{
		/// <summary />
		public LcmCommitLogFullException(string message, bool recordLargerThanLog)
			: base(message)
		{
			RecordLargerThanLog = recordLargerThanLog;
		}

		/// <summary>
		/// True when this save alone is larger than the whole commit log.
		/// </summary>
		public bool RecordLargerThanLog { get; }
	}
}
