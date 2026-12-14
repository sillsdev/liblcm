// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Linq;
using NUnit.Framework;
using SIL.LCModel.Infrastructure;

namespace SIL.LCModel.DomainImpl
{
	/// <summary>
	/// Tests of the AmbiguityPattern and ConcurrentForm classes (liblcm#428).
	/// </summary>
	[TestFixture]
	public class AmbiguityPatternTests : MemoryOnlyBackendProviderRestoredForEachTestTestBase
	{
		private IMoStemMsa MakeMsa(ILexEntry entry)
		{
			var msa = Cache.ServiceLocator.GetInstance<IMoStemMsaFactory>().Create();
			entry.MorphoSyntaxAnalysesOC.Add(msa);
			return msa;
		}

		private ILexEntry MakeEntry()
		{
			return Cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
		}

		private IConcurrentForm AddForm(IAmbiguityPattern pattern, params IMoMorphSynAnalysis[] msas)
		{
			var form = Cache.ServiceLocator.GetInstance<IConcurrentFormFactory>().Create();
			pattern.FormsOS.Add(form);
			foreach (var msa in msas)
				form.MorphemesRS.Add(msa);
			return form;
		}

		private IAmbiguityPattern MakePattern()
		{
			var pattern = Cache.ServiceLocator.GetInstance<IAmbiguityPatternFactory>().Create();
			Cache.LangProject.MorphologicalDataOA.AmbiguityPatternsOC.Add(pattern);
			return pattern;
		}

		private ICmAgent MakeAgent(bool human)
		{
			var agent = Cache.ServiceLocator.GetInstance<ICmAgentFactory>().Create();
			Cache.LangProject.AnalyzingAgentsOC.Add(agent);
			agent.Human = human;
			return agent;
		}

		/// <summary>A pattern is owned by the morphological data and keeps its forms in order.</summary>
		[Test]
		public void Pattern_OwnedByMorphData_FormsKeepOrder()
		{
			var entry = MakeEntry();
			var ttt = MakeMsa(entry);
			var tt = MakeMsa(entry);
			var t = MakeMsa(entry);
			var pattern = MakePattern();
			var f1 = AddForm(pattern, ttt);
			var f2 = AddForm(pattern, tt, t);

			Assert.That(pattern.Owner, Is.SameAs(Cache.LangProject.MorphologicalDataOA));
			Assert.That(pattern.FormsOS.ToArray(), Is.EqualTo(new[] { f1, f2 }));
			Assert.That(f2.MorphemesRS.ToArray(), Is.EqualTo(new IMoMorphSynAnalysis[] { tt, t }), "surface order");
			Assert.That(pattern.DefinitionProblems, Is.Empty);
			Assert.That(pattern.IsBroken, Is.False);
		}

		/// <summary>An empty alternative is a form with zero morphemes, at most one per pattern.</summary>
		[Test]
		public void EmptyForm_IsValid_AtMostOne()
		{
			var entry = MakeEntry();
			var nominalizer = MakeMsa(entry);
			var pattern = MakePattern();
			AddForm(pattern); // X
			AddForm(pattern, nominalizer); // X + -Ø
			Assert.That(pattern.HasEmptyForm, Is.True);
			Assert.That(pattern.FormsOS[0].IsEmptyAlternative, Is.True);
			Assert.That(pattern.FormsOS[1].IsEmptyAlternative, Is.False);
			Assert.That(pattern.DefinitionProblems, Is.Empty);

			AddForm(pattern); // a second empty form
			Assert.That(pattern.DefinitionProblems, Has.Count.EqualTo(1));
			Assert.That(pattern.DefinitionProblems[0], Does.Contain("at most one empty"));
		}

		/// <summary>One form is no ambiguity; identical forms are no ambiguity either.</summary>
		[Test]
		public void DefinitionProblems_TooFewAndDuplicateForms()
		{
			var entry = MakeEntry();
			var a = MakeMsa(entry);
			var pattern = MakePattern();
			AddForm(pattern, a);
			Assert.That(pattern.DefinitionProblems.Single(), Does.Contain("at least two"));
			AddForm(pattern, a);
			Assert.That(pattern.DefinitionProblems.Single(), Does.Contain("same morphemes"));
		}

		/// <summary>Narrowing and the Guide link are references; none is required.</summary>
		[Test]
		public void Narrowing_IsOptionalReferences()
		{
			var pattern = MakePattern();
			Assert.That(pattern.PartOfSpeechRA, Is.Null);
			Assert.That(pattern.InflectionClassRA, Is.Null);
			Assert.That(pattern.SlotRA, Is.Null);
			Assert.That(pattern.GuideSectionRA, Is.Null);

			var services = Cache.ServiceLocator;
			Cache.LangProject.PartsOfSpeechOA = services.GetInstance<ICmPossibilityListFactory>().Create();
			var noun = services.GetInstance<IPartOfSpeechFactory>().Create();
			Cache.LangProject.PartsOfSpeechOA.PossibilitiesOS.Add(noun);
			var slot = services.GetInstance<IMoInflAffixSlotFactory>().Create();
			noun.AffixSlotsOC.Add(slot);
			var cls = services.GetInstance<IMoInflClassFactory>().Create();
			noun.InflectionClassesOC.Add(cls);

			pattern.PartOfSpeechRA = noun;
			pattern.SlotRA = slot;
			pattern.InflectionClassRA = cls;
			Assert.That(pattern.PartOfSpeechRA, Is.SameAs(noun));
			Assert.That(pattern.SlotRA, Is.SameAs(slot));
			Assert.That(pattern.InflectionClassRA, Is.SameAs(cls));
		}

		/// <summary>Status records who proposed (person or agent) and who approved.</summary>
		[Test]
		public void Status_ProposedApprovedRetired()
		{
			var robot = MakeAgent(false);
			var person = MakeAgent(true);
			var pattern = MakePattern();
			var when = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
			pattern.ProposedByRA = robot;
			pattern.DateProposed = when;
			Assert.That(pattern.IsApproved, Is.False);

			pattern.Approve(person, when.AddDays(1));
			Assert.That(pattern.ApprovedByRA.Human, Is.True);
			Assert.That(pattern.ProposedByRA.Human, Is.False);
			Assert.That(pattern.IsApproved, Is.True);

			pattern.Retire(person, when.AddDays(2));
			Assert.That(pattern.IsRetired, Is.True);
			Assert.That(pattern.IsApproved, Is.False, "a retired pattern counts for nothing");
			// Retiring again keeps the first retirement.
			pattern.Retire(robot, when.AddDays(3));
			Assert.That(pattern.RetiredByRA, Is.SameAs(person));
			Assert.That(pattern.DateRetired, Is.EqualTo(when.AddDays(2)));
			Assert.That(Cache.LangProject.MorphologicalDataOA.AmbiguityPatternsOC, Contains.Item(pattern),
				"retired in place, not deleted");
		}

		/// <summary>Deleting a referenced MSA marks the form broken; it never silently shortens.</summary>
		[Test]
		public void DeletingReferencedMsa_MarksFormBroken()
		{
			var entry = MakeEntry();
			var tt = MakeMsa(entry);
			var t = MakeMsa(entry);
			var ttt = MakeMsa(entry);
			var pattern = MakePattern();
			var f1 = AddForm(pattern, ttt);
			var f2 = AddForm(pattern, tt, t);
			Assert.That(f2.IsBroken, Is.False);

			((ICmObjectInternal)t).DeleteObject();

			Assert.That(f2.IsBroken, Is.True);
			Assert.That(f2.RemovedMorphemeCount, Is.EqualTo(1));
			Assert.That(f1.IsBroken, Is.False, "the other form is untouched");
			Assert.That(pattern.IsBroken, Is.True);
			Assert.That(f2.IsEmptyAlternative, Is.False, "a broken form is not the empty alternative");
			Assert.That(pattern.DefinitionProblems, Has.Some.Contains("lost a morpheme"));
		}

		/// <summary>The only morpheme of a form is deleted: broken, not silently the empty alternative.</summary>
		[Test]
		public void DeletingOnlyMorpheme_IsBrokenNotEmpty()
		{
			var entry = MakeEntry();
			var a = MakeMsa(entry);
			var pattern = MakePattern();
			var form = AddForm(pattern, a);
			AddForm(pattern);

			((ICmObjectInternal)a).DeleteObject();

			Assert.That(form.MorphemesRS.Count, Is.EqualTo(0));
			Assert.That(form.IsBroken, Is.True);
			Assert.That(form.IsEmptyAlternative, Is.False);
			Assert.That(pattern.HasEmptyForm, Is.True, "only the real empty form");
		}

		/// <summary>Undoing the deletion restores the reference and clears the mark.</summary>
		[Test]
		public void UndoDelete_RestoresFormAndClearsBroken()
		{
			var entry = MakeEntry();
			var a = MakeMsa(entry);
			var b = MakeMsa(entry);
			var pattern = MakePattern();
			var form = AddForm(pattern, a, b);
			m_actionHandler.EndUndoTask();

			UndoableUnitOfWorkHelper.Do("undo", "redo", m_actionHandler,
				() => ((ICmObjectInternal)b).DeleteObject());
			Assert.That(form.IsBroken, Is.True);
			Assert.That(form.MorphemesRS.Count, Is.EqualTo(1));

			m_actionHandler.Undo();
			Assert.That(form.IsBroken, Is.False);
			Assert.That(form.RemovedMorphemeCount, Is.EqualTo(0));
			Assert.That(form.MorphemesRS.Count, Is.EqualTo(2));
		}

		/// <summary>Deleting the pattern deletes its forms but not the MSAs they referred to.</summary>
		[Test]
		public void DeletingPattern_DeletesFormsNotMsas()
		{
			var entry = MakeEntry();
			var a = MakeMsa(entry);
			var pattern = MakePattern();
			var form = AddForm(pattern, a);
			AddForm(pattern);

			Cache.LangProject.MorphologicalDataOA.AmbiguityPatternsOC.Remove(pattern);

			Assert.That(Cache.ServiceLocator.GetInstance<IConcurrentFormRepository>().Count, Is.EqualTo(0));
			Assert.That(entry.MorphoSyntaxAnalysesOC, Contains.Item(a));
		}

		/// <summary>The parser's prohibition list is a different list and is not affected.</summary>
		[Test]
		public void Pattern_DoesNotAppearAsProhibition()
		{
			MakePattern();
			Assert.That(Cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC, Is.Empty);
		}
	}
}
