// Copyright (c) 2026 SIL International
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NUnit.Framework;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.TestUtilities;

namespace SIL.LCModel.Infrastructure.Impl
{
	/// <summary>
	/// Tests of a project in an <see cref="IObjectStore"/>.
	/// </summary>
	[TestFixture]
	public sealed class ExternalBackendProviderTests
	{
		private TemporaryFolder m_folder;
		private ILcmDirectories m_directories;
		private InMemoryObjectStoreFactory m_stores;
		private string m_path;
		private LcmCache m_cache;

		/// <summary/>
		[SetUp]
		public void SetUp()
		{
			m_folder = new TemporaryFolder("ExternalBackendProviderTests");
			m_directories = new TestLcmDirectories(m_folder.Path);
			m_stores = new InMemoryObjectStoreFactory();
			Directory.CreateDirectory(Path.Combine(m_folder.Path, "Project"));
			m_path = Path.Combine(m_folder.Path, "Project", "Project.store");
			m_cache = LcmCache.CreateCacheWithNewBlankLangProj(ProjectId(), "en", "fr", "en", new DummyLcmUI(), m_directories, Settings());
			Save();
		}

		/// <summary/>
		[TearDown]
		public void TearDown()
		{
			m_cache?.Dispose();
			m_folder.Dispose();
		}

		private InMemoryObjectStoreFactory.Project Store => m_stores.Get(m_path);

		private TestProjectId ProjectId()
		{
			return new TestProjectId(BackendProviderType.kExternalStoreWithMemoryOnlyWsMgr, m_path);
		}

		private LcmSettings Settings()
		{
			return new LcmSettings { ObjectStoreFactory = m_stores };
		}

		private LcmCache Open(LcmSettings settings = null)
		{
			return LcmCache.CreateCacheFromExistingData(ProjectId(), "en", new DummyLcmUI(), m_directories,
				settings ?? Settings(), new DummyProgressDlg());
		}

		private void Reopen()
		{
			m_cache.Dispose();
			m_cache = null;
			m_cache = Open();
		}

		private void Save()
		{
			m_cache.ServiceLocator.GetInstance<IUndoStackManager>().Save();
		}

		private void Change(Action change)
		{
			UndoableUnitOfWorkHelper.Do("undo", "redo", m_cache.ActionHandlerAccessor, change);
		}

		private T Get<T>(Guid id) where T : ICmObject
		{
			return (T) m_cache.ServiceLocator.GetObject(id);
		}

		private ILexEntry AddEntry(string form, params string[] glosses)
		{
			ILexEntry entry = null;
			Change(() =>
			{
				entry = m_cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
				entry.LexemeFormOA = m_cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
				entry.LexemeFormOA.Form.VernacularDefaultWritingSystem = TsStringUtils.MakeString(form, m_cache.DefaultVernWs);
				foreach (var gloss in glosses)
				{
					var sense = m_cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
					entry.SensesOS.Add(sense);
					sense.Gloss.AnalysisDefaultWritingSystem = TsStringUtils.MakeString(gloss, m_cache.DefaultAnalWs);
				}
			});
			return entry;
		}

		private static Dictionary<Guid, string> AllXml(LcmCache cache)
		{
			var converter = new StoredObjectConverter(cache.ServiceLocator.GetInstance<IFwMetaDataCacheManaged>());
			return cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances().ToDictionary(
				obj => obj.Guid,
				obj => Encoding.UTF8.GetString(StoredObjectConverter.ToXml(converter.FromXml(((ICmObjectInternal) obj).ToXmlBytes()))));
		}

		/// <summary/>
		[Test]
		public void AProjectIsTheSameAfterReopening()
		{
			AddEntry("one", "first", "second");
			Save();
			var before = AllXml(m_cache);

			Reopen();

			Assert.That(AllXml(m_cache), Is.EquivalentTo(before));
			Assert.That(before.Count, Is.EqualTo(Store.Objects.Count));
		}

		/// <summary>The writing systems' definitions aren't in the store, so another computer doesn't have them.</summary>
		[Test]
		public void TextInAnUndefinedWritingSystemIsKept()
		{
			var entry = AddEntry("one");
			Change(() =>
			{
				var german = ((ILgWritingSystemFactory) m_cache.ServiceLocator.WritingSystemManager).get_Engine("de").Handle;
				entry.LexemeFormOA.Form.set_String(german, TsStringUtils.MakeString("eins", german));
			});
			Save();
			var before = AllXml(m_cache);

			Reopen();

			Assert.That(m_cache.ServiceLocator.WritingSystemManager.GetWsFromStr("de"), Is.EqualTo(0), "Not a test otherwise");
			Assert.That(AllXml(m_cache), Is.EquivalentTo(before));
			Assert.That(Encoding.UTF8.GetString(((ICmObjectInternal) Get<IMoForm>(entry.LexemeFormOA.Guid)).ToXmlBytes()), Does.Contain("eins"));
		}

		/// <summary/>
		[Test]
		public void OnlyChangesAreSaved()
		{
			var entry = AddEntry("one", "first", "second");
			var senseId = entry.SensesOS[1].Guid;
			Save();
			Reopen();
			Save();
			var before = Store.Objects[senseId];
			Store.Commits.Clear();

			Change(() => Get<ILexSense>(senseId).Gloss.AnalysisDefaultWritingSystem =
				TsStringUtils.MakeString("changed", m_cache.DefaultAnalWs));
			Save();
			Save();

			Assert.That(Store.Commits.Count, Is.EqualTo(1), "Saving without changes must not reach the store");
			var commit = Store.Commits[0];
			Assert.That(commit.Deleted, Is.Empty);
			Assert.That(commit.CustomFields, Is.Null);
			// The entry too, because its modification date changed.
			Assert.That(commit.Saved.Select(obj => obj.ClassName), Is.EquivalentTo(new[] { "LexSense", "LexEntry" }));
			var after = commit.Saved.Single(obj => obj.Id == senseId);
			Assert.That(after.Fields.Select(Describe).Except(before.Fields.Select(Describe)),
				Is.EqualTo(new[] { "Gloss en <AUni ws=\"en\">changed</AUni> " }));
		}

		private static string Describe(StoredField field)
		{
			return $"{field.Name} {field.Alt} {field.Xml} {string.Join(",", field.Targets)}";
		}

		/// <summary/>
		[Test]
		public void MovingReorderingAndDeletingAreSaved()
		{
			var from = AddEntry("from", "a", "b", "c").Guid;
			var to = AddEntry("to", "d").Guid;
			Save();

			Change(() =>
			{
				var source = Get<ILexEntry>(from);
				source.SensesOS.MoveTo(0, 0, source.SensesOS, 3); // b c a
				Get<ILexEntry>(to).SensesOS.Insert(0, source.SensesOS[0]);
				source.SensesOS.RemoveAt(0); // c
			});
			Save();
			Reopen();

			Assert.That(Glosses(from), Is.EqualTo(new[] { "a" }));
			Assert.That(Glosses(to), Is.EqualTo(new[] { "b", "d" }));

			Change(() => Get<ILexEntry>(from).Delete());
			Save();
			Assert.That(Store.Objects.ContainsKey(from), Is.False);
			Reopen();
			Assert.That(AllXml(m_cache).ContainsKey(from), Is.False);
			Assert.That(Glosses(to), Is.EqualTo(new[] { "b", "d" }));
		}

		private string[] Glosses(Guid entry)
		{
			return Get<ILexEntry>(entry).SensesOS.Select(sense => sense.Gloss.AnalysisDefaultWritingSystem.Text).ToArray();
		}

		/// <summary/>
		[Test]
		public void UndoingASavedDeletionBringsTheObjectsBack()
		{
			var entry = AddEntry("one", "a", "b").Guid;
			Save();
			var before = AllXml(m_cache);

			Change(() => Get<ILexEntry>(entry).Delete());
			Save();
			m_cache.ActionHandlerAccessor.Undo();
			Save();
			Reopen();

			Assert.That(AllXml(m_cache), Is.EquivalentTo(before));
		}

		/// <summary/>
		[TestCase("a & b < c > d \" '")]
		[TestCase("line\nbreak\ttab")]
		[TestCase(" spaces ")]
		[TestCase("नि \U0001F600 é")]
		public void TextIsStoredExactly(string text)
		{
			var id = AddEntry("one", "a").Guid;
			var bold = TsStringUtils.MakeString(text, m_cache.DefaultAnalWs).GetBldr();
			bold.SetIntPropValues(0, 1, (int) FwTextPropType.ktptBold, (int) FwTextPropVar.ktpvEnum, (int) FwTextToggleVal.kttvForceOn);
			var formatted = bold.GetString();
			Change(() =>
			{
				Get<ILexEntry>(id).Comment.AnalysisDefaultWritingSystem = formatted;
				Get<ILexEntry>(id).SensesOS[0].ScientificName = formatted;
			});
			Save();
			var before = AllXml(m_cache);
			Reopen();

			Assert.That(AllXml(m_cache), Is.EquivalentTo(before));
			var stored = Get<ILexEntry>(id).Comment.AnalysisDefaultWritingSystem;
			Assert.That(stored.Text, Is.EqualTo(TsStringUtils.MakeString(text, m_cache.DefaultAnalWs).get_NormalizedForm(
				FwNormalizationMode.knmNFD).Text));
			Assert.That(stored.RunCount, Is.EqualTo(formatted.RunCount));
		}

		/// <summary/>
		[Test]
		public void CustomFieldsAreSaved()
		{
			var entry = AddEntry("one", "a").Guid;
			var field = AddCustomField("Other & more", CellarPropertyType.MultiUnicode, 0);
			var list = AddCustomField("People", CellarPropertyType.ReferenceCollection, CmPersonTags.kClassId);
			var sda = m_cache.DomainDataByFlid;
			Change(() => sda.SetMultiStringAlt(Get<ILexEntry>(entry).Hvo, field.Id, m_cache.DefaultAnalWs,
				TsStringUtils.MakeString("custom text", m_cache.DefaultAnalWs)));
			Save();
			Assert.That(Store.Commits.Last().CustomFields.Count, Is.EqualTo(2));

			Reopen();

			var mdc = m_cache.ServiceLocator.GetInstance<IFwMetaDataCacheManaged>();
			var flid = mdc.GetFieldId("LexEntry", field.Name, false);
			Assert.That(mdc.GetFieldType(flid), Is.EqualTo((int) CellarPropertyType.MultiUnicode));
			Assert.That(mdc.GetFieldLabel(flid), Is.EqualTo("Other & more"));
			Assert.That(m_cache.DomainDataByFlid.get_MultiStringAlt(Get<ILexEntry>(entry).Hvo, flid, m_cache.DefaultAnalWs).Text,
				Is.EqualTo("custom text"));
			Assert.That(mdc.GetDstClsId(mdc.GetFieldId("LexEntry", list.Name, false)), Is.EqualTo(CmPersonTags.kClassId));

			Store.Commits.Clear();
			Change(() => Get<ILexEntry>(entry).SensesOS[0].Source = TsStringUtils.MakeString("x", m_cache.DefaultAnalWs));
			Save();
			Assert.That(Store.Commits.Single().CustomFields, Is.Null, "They haven't changed since the project was opened");
		}

		private FieldDescription AddCustomField(string name, CellarPropertyType type, int destinationClass)
		{
			var field = new FieldDescription(m_cache)
			{
				Userlabel = name, Name = name, HelpString = "help", Class = LexEntryTags.kClassId, Type = type,
				DstCls = destinationClass, WsSelector = -1
			};
			field.UpdateCustomField();
			return field;
		}

		/// <summary/>
		[Test]
		public void ChangesStayUnsavedWhenTheStoreFails()
		{
			AddCustomField("Other", CellarPropertyType.Integer, 0);
			var entry = AddEntry("one", "a").Guid;
			Store.FailNextCommit = new IOException("The disk is full");

			Assert.That(Save, Throws.TypeOf<IOException>());
			Assert.That(m_cache.ServiceLocator.GetInstance<IUndoStackManager>().HasUnsavedChanges, Is.True);
			Assert.That(Store.Objects.ContainsKey(entry), Is.False);

			Save();
			Assert.That(Store.CustomFields.Select(field => field.Name), Is.EqualTo(new[] { "Other" }));
			Assert.That(m_cache.ServiceLocator.GetInstance<IUndoStackManager>().HasUnsavedChanges, Is.False);
			Reopen();
			Assert.That(Glosses(entry), Is.EqualTo(new[] { "a" }));
		}

		/// <summary/>
		[Test]
		public void AnOlderProjectIsMigrated()
		{
			AddEntry("one", "a");
			Save();
			var before = AllXml(m_cache);
			m_cache.Dispose();
			m_cache = null;
			Store.ModelVersion = BackendProvider.ModelVersion - 1;

			Assert.That(() => Open(new LcmSettings { ObjectStoreFactory = m_stores, DisableDataMigration = true }),
				Throws.TypeOf<LcmDataMigrationForbiddenException>());
			Assert.That(Store.IsOpen, Is.False, "The store must be closed when opening the project fails");

			m_cache = Open();
			Assert.That(Store.ModelVersion, Is.EqualTo(BackendProvider.ModelVersion));
			Assert.That(AllXml(m_cache).Keys, Is.SupersetOf(before.Keys));
		}

		/// <summary/>
		[Test]
		public void ANewerProjectIsRefused()
		{
			m_cache.Dispose();
			m_cache = null;
			Store.ModelVersion = BackendProvider.ModelVersion + 1;
			var id = Guid.NewGuid();
			Store.Objects.Add(id, new StoredObject(id, "ClassOfTheFuture", null, new StoredField[0]));

			Assert.That(() => Open(), Throws.TypeOf<LcmNewerVersionException>());
			Assert.That(Store.IsOpen, Is.False);
		}

		/// <summary/>
		[Test]
		public void AProjectCannotBeOpenedTwice()
		{
			Assert.That(() => Open(), Throws.TypeOf<LcmFileLockedException>());

			// The failed attempt must not have closed the store.
			var entry = AddEntry("one", "a").Guid;
			Save();
			Assert.That(Store.Objects.ContainsKey(entry), Is.True);
		}

		/// <summary/>
		[Test]
		public void AStoreNeedsAFactory()
		{
			Assert.That(() => Open(new LcmSettings()), Throws.InvalidOperationException.With.Message.Contains("ObjectStoreFactory"));
		}

		/// <summary/>
		[Test]
		public void ARenamedProjectCanStillBeSaved()
		{
			var setup = m_cache.ServiceLocator.GetInstance<IDataSetup>();
			Directory.CreateDirectory(Path.Combine(m_folder.Path, "Taken"));
			File.WriteAllText(Path.Combine(m_folder.Path, "Taken", "file.txt"), "");
			Assert.That(setup.RenameDatabase("Taken"), Is.False);
			Assert.That(File.Exists(m_path), Is.True);

			Assert.That(setup.RenameDatabase("Renamed"), Is.True);
			Assert.That(File.Exists(m_path), Is.False);
			m_path = Path.Combine(m_folder.Path, "Renamed", "Renamed.store");
			Assert.That(m_cache.ProjectId.Path, Is.EqualTo(m_path));

			var entry = AddEntry("one", "a").Guid;
			Save();
			Reopen();
			Assert.That(Glosses(entry), Is.EqualTo(new[] { "a" }));
		}

		/// <summary>
		/// The same object from a file (indented, sorted attributes) and from memory.
		/// </summary>
		[Test]
		public void EqualDataHasEqualXml()
		{
			const string id = "0b0a5a5b-5d5c-4d6e-9d0a-1a2b3c4d5e6f";
			var converter = new StoredObjectConverter(m_cache.ServiceLocator.GetInstance<IFwMetaDataCacheManaged>());
			var file = converter.FromXml(Encoding.UTF8.GetBytes($"<rt class=\"LexEntry\" guid=\"{id}\">\r\n" +
				"<Comment>\r\n<AStr ws=\"en\">\r\n<Run bold=\"on\" ws=\"en\"> </Run>\r\n<Run ws=\"en\">x\r\ny</Run>\r\n</AStr>\r\n</Comment>\r\n" +
				$"<Senses>\r\n<objsur guid=\"{id}\" t=\"o\" />\r\n</Senses>\r\n<HomographNumber val=\"0\" />\r\n</rt>"));
			var memory = converter.FromXml(Encoding.UTF8.GetBytes($"<rt guid=\"{id}\" class=\"LexEntry\">" +
				"<Comment><AStr ws=\"en\"><Run ws=\"en\" bold=\"on\"> </Run><Run ws=\"en\">x\ny</Run></AStr></Comment>" +
				$"<Senses><objsur guid=\"{id}\" t=\"o\"/></Senses><HomographNumber val=\"0\"/></rt>"));

			Assert.That(file.Fields.Select(Describe), Is.EqualTo(memory.Fields.Select(Describe)));
			Assert.That(file.Fields[0].Xml, Is.EqualTo("<AStr ws=\"en\"><Run bold=\"on\" ws=\"en\"> </Run><Run ws=\"en\">x\ny</Run></AStr>"));
			Assert.That(XElement.Parse(Encoding.UTF8.GetString(StoredObjectConverter.ToXml(file))).Elements().Count(), Is.EqualTo(3));
		}

		/// <summary/>
		[Test]
		public void AFieldThatIsNotInTheModelIsRefused()
		{
			var converter = new StoredObjectConverter(m_cache.ServiceLocator.GetInstance<IFwMetaDataCacheManaged>());
			Assert.That(() => converter.FromXml(Encoding.UTF8.GetBytes(
				$"<rt class=\"LexEntry\" guid=\"{Guid.NewGuid()}\"><Nonsense val=\"1\"/></rt>")), Throws.TypeOf<InvalidDataException>());
		}
	}
}
