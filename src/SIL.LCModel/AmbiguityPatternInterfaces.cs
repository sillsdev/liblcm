// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)
//
// Hand-written members of the AmbiguityPattern and ConcurrentForm model classes.

using System;
using System.Collections.Generic;

namespace SIL.LCModel
{
	/// <summary>
	/// An expected-ambiguity pattern: alternative morpheme sequences that spell the same word.
	/// The parser ignores it.
	/// </summary>
	public partial interface IAmbiguityPattern
	{
		/// <summary>
		/// True when the pattern has been retired (RetiredBy or DateRetired is set). A retired
		/// pattern is kept in place and counts for nothing.
		/// </summary>
		bool IsRetired { get; }

		/// <summary>
		/// True when someone has approved the pattern and it is not retired.
		/// </summary>
		bool IsApproved { get; }

		/// <summary>
		/// True when any form is broken: a morpheme it referred to was deleted. A broken pattern
		/// counts for nothing until a person replaces it (new pattern, old one retired).
		/// </summary>
		bool IsBroken { get; }

		/// <summary>
		/// True when one of the forms has no morphemes ("no extra morpheme").
		/// </summary>
		bool HasEmptyForm { get; }

		/// <summary>
		/// What is wrong with the pattern as a definition, as short messages; empty when nothing
		/// is. A pattern needs at least two forms, at most one empty form, and no two forms
		/// with the same morphemes.
		/// </summary>
		IList<string> DefinitionProblems { get; }

		/// <summary>
		/// Retire the pattern in place: record who and when. Idempotent: the first retirement
		/// is kept. Never deletes anything.
		/// </summary>
		void Retire(ICmAgent by, DateTime when);

		/// <summary>
		/// Record an approval.
		/// </summary>
		void Approve(ICmAgent by, DateTime when);
	}

	/// <summary>
	/// One alternative of an ambiguity pattern.
	/// </summary>
	public partial interface IConcurrentForm
	{
		/// <summary>
		/// True when the form has no morphemes and is not broken: "no extra morpheme".
		/// </summary>
		bool IsEmptyAlternative { get; }
	}
}
