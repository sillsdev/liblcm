// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)
//
// Overrides of the generated AmbiguityPattern and ConcurrentForm classes.

using System;
using System.Collections.Generic;
using System.Linq;
using SIL.LCModel.Infrastructure;

namespace SIL.LCModel.DomainImpl
{
	internal partial class AmbiguityPattern
	{
		/// <inheritdoc />
		public bool IsRetired
		{
			get { return RetiredByRA != null || DateRetired != default(DateTime); }
		}

		/// <inheritdoc />
		public bool IsApproved
		{
			get { return !IsRetired && ApprovedByRA != null; }
		}

		/// <inheritdoc />
		public bool IsBroken
		{
			get { return FormsOS.Any(f => f.IsBroken); }
		}

		/// <inheritdoc />
		public bool HasEmptyForm
		{
			get { return FormsOS.Any(f => f.IsEmptyAlternative); }
		}

		/// <inheritdoc />
		public IList<string> DefinitionProblems
		{
			get
			{
				var problems = new List<string>();
				if (FormsOS.Count < 2)
					problems.Add("A pattern needs at least two forms.");
				if (FormsOS.Count(f => f.IsEmptyAlternative) > 1)
					problems.Add("A pattern may have at most one empty form.");
				var seen = new HashSet<string>();
				foreach (var form in FormsOS)
				{
					if (form.IsBroken)
					{
						problems.Add("A form lost a morpheme it referred to.");
						continue;
					}
					if (form.IsEmptyAlternative)
						continue; // more than one empty form is reported above
					var key = string.Join(" ", form.MorphemesRS.Select(m => m.Guid.ToString()));
					if (!seen.Add(key))
						problems.Add("Two forms have the same morphemes.");
				}
				return problems;
			}
		}

		/// <inheritdoc />
		public void Retire(ICmAgent by, DateTime when)
		{
			if (IsRetired)
				return;
			RetiredByRA = by;
			DateRetired = when;
		}

		/// <inheritdoc />
		public void Approve(ICmAgent by, DateTime when)
		{
			ApprovedByRA = by;
			DateApproved = when;
		}
	}

	internal partial class ConcurrentForm
	{
		/// <inheritdoc />
		public bool IsEmptyAlternative
		{
			get { return !IsBroken && MorphemesRS.Count == 0; }
		}

		/// <summary>
		/// A referenced analysis is going away (or being taken out): mark the form broken rather
		/// than letting it silently become a shorter, different alternative.
		/// </summary>
		protected override void RemoveObjectSideEffectsInternal(RemoveObjectEventArgs e)
		{
			base.RemoveObjectSideEffectsInternal(e);
			if (e.Flid != ConcurrentFormTags.kflidMorphemes)
				return;
			IsBroken = true;
			RemovedMorphemeCount++;
		}
	}
}
