// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Infrastructure.Impl;
using SIL.LCModel.Utils;
using SIL.Threading;

namespace SIL.LCModel
{
	/// <summary>
	/// Tests how a shared XML peer gathers the commits other peers made since it last looked
	/// (GetUnseenForeignChanges). Two caches in this process open one project with
	/// <see cref="BackendProviderType.kSharedXML"/>; the first one opened is the master.
	/// </summary>
	[TestFixture]
	public class SharedXMLBackendForeignChangesTests
	{
		private string m_baseDirectory;
		private ILcmDirectories m_directories;
		private readonly List<LcmCache> m_openCaches = new List<LcmCache>();

		[OneTimeSetUp]
		public void FixtureSetup()
		{
			m_baseDirectory = Path.Combine(Path.GetTempPath(), "SharedXmlForeign_" + Path.GetRandomFileName());
			Directory.CreateDirectory(m_baseDirectory);
			m_directories = new TestLcmDirectories(m_baseDirectory);
		}

		[OneTimeTearDown]
		public void FixtureTeardown()
		{
			try { Directory.Delete(m_baseDirectory, true); }
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}

		[TearDown]
		public void TearDown()
		{
			// Dispose in reverse so the master, opened first, shuts down last and flushes the log.
			for (int i = m_openCaches.Count - 1; i >= 0; i--)
				m_openCaches[i].Dispose();
			m_openCaches.Clear();
		}

		/// <summary>
		/// Each of N unseen commits adds one entry, so the master must see exactly N new objects,
		/// each once (issue #418: it used to see 1+2+...+N).
		/// </summary>
		[Test]
		public void SeveralUnseenCommits_EachNewObjectReportedOnce()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			const int commits = 4;
			var guids = new List<Guid>();
			for (int i = 0; i < commits; i++)
			{
				guids.Add(CreateEntry(peer, "entry" + i));
				Save(peer);
			}

			UnseenChanges unseen = GetUnseenForeignChanges(master);

			Assert.That(unseen.Newbies.Select(n => n.Guid), Is.EquivalentTo(guids));
			Assert.That(unseen.Dirtballs.Select(d => d.Guid), Is.Unique);
			Assert.That(unseen.Goners.Select(g => g.Guid), Is.Unique);
		}

		/// <summary>
		/// A peer that is N commits behind takes in every one of the N new entries when it saves.
		/// </summary>
		[Test]
		public void BehindPeerSave_ReconcilesEveryNewEntry()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			const int commits = 10;
			var guids = new List<Guid>();
			for (int i = 0; i < commits; i++)
			{
				guids.Add(CreateEntry(peer, "entry" + i));
				Save(peer);
			}

			Save(master);

			Assert.That(guids.Where(g => !master.ServiceLocator.ObjectRepository.IsValidObjectId(g)), Is.Empty);
			Assert.That(UndoStackManager(master).HasUnsavedChanges, Is.False);
		}

		/// <summary>
		/// An object created in one unseen commit and deleted in a later one nets out: the master
		/// is told neither that it is new nor that it is gone.
		/// </summary>
		[Test]
		public void CreateThenDeleteAcrossUnseenCommits_NetsOut()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			Guid kept = CreateEntry(peer, "kept");
			Guid transient = CreateEntry(peer, "transient");
			Save(peer);
			DeleteObject(peer, transient);
			Save(peer);

			UnseenChanges unseen = GetUnseenForeignChanges(master);

			Assert.That(unseen.Newbies.Select(n => n.Guid), Is.EquivalentTo(new[] { kept }));
			Assert.That(unseen.Goners.Select(g => g.Guid), Does.Not.Contain(transient));
		}

		/// <summary>
		/// When the behind peer saves, an object a later unseen commit deleted stays deleted
		/// rather than being re-created from the earlier commit that added it.
		/// </summary>
		[Test]
		public void BehindPeerSave_DoesNotRecreateObjectDeletedInLaterCommit()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			Guid kept = CreateEntry(peer, "kept");
			Guid transient = CreateEntry(peer, "transient");
			Save(peer);
			DeleteObject(peer, transient);
			Save(peer);

			Save(master);

			Assert.That(master.ServiceLocator.ObjectRepository.IsValidObjectId(kept), Is.True);
			Assert.That(master.ServiceLocator.ObjectRepository.IsValidObjectId(transient), Is.False);
		}

		private string CreateProject()
		{
			string name = "SharedForeign" + Guid.NewGuid().ToString("N").Substring(0, 8);
			return LcmCache.CreateNewLangProj(new DummyProgressDlg(), name, m_directories,
				new SingleThreadedSynchronizeInvoke());
		}

		private LcmCache Open(string fwdata)
		{
			var cache = LcmCache.CreateCacheFromExistingData(new TestProjectId(BackendProviderType.kSharedXML, fwdata),
				"en", new FakeLcmUI(), m_directories, new LcmSettings(), new DummyProgressDlg());
			Assert.That(cache.ServiceLocator.GetInstance<IDataSetup>(), Is.InstanceOf<SharedXMLBackendProvider>());
			m_openCaches.Add(cache);
			return cache;
		}

		private static Guid CreateEntry(LcmCache cache, string residue)
		{
			Guid guid = Guid.Empty;
			NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
			{
				ILexEntry entry = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
				entry.LiftResidue = residue;
				guid = entry.Guid;
			});
			return guid;
		}

		private static void DeleteObject(LcmCache cache, Guid guid) =>
			NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
				() => cache.ServiceLocator.GetObject(guid).Delete());

		private static void Save(LcmCache cache) => UndoStackManager(cache).Save();

		private static IUndoStackManager UndoStackManager(LcmCache cache) =>
			cache.ServiceLocator.GetInstance<IUndoStackManager>();

		private sealed class UnseenChanges
		{
			public List<ICmObjectSurrogate> Newbies;
			public List<ICmObjectSurrogate> Dirtballs;
			public List<ICmObjectId> Goners;
		}

		/// <summary>
		/// Calls the private GetUnseenForeignChanges under the commit-log lock. The metadata is not
		/// saved back, so the log and the peer's generation are left as they were.
		/// </summary>
		private static UnseenChanges GetUnseenForeignChanges(LcmCache cache)
		{
			var provider = (SharedXMLBackendProvider)cache.ServiceLocator.GetInstance<IDataSetup>();
			const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
			Type type = typeof(SharedXMLBackendProvider);
			var mutex = (GlobalMutex)type.GetField("m_commitLogMutex", flags).GetValue(provider);
			var metadataFile = (MemoryMappedFile)type.GetField("m_commitLogMetadata", flags).GetValue(provider);
			using (mutex.Lock())
			using (MemoryMappedViewStream stream = metadataFile.CreateViewStream())
			{
				object metadata = type.GetMethod("GetMetadata", BindingFlags.Static | BindingFlags.NonPublic)
					.Invoke(null, new object[] { stream });
				var args = new[] { metadata, null, null, null };
				type.GetMethod("GetUnseenForeignChanges", flags).Invoke(provider, args);
				return new UnseenChanges
				{
					Newbies = (List<ICmObjectSurrogate>)args[1],
					Dirtballs = (List<ICmObjectSurrogate>)args[2],
					Goners = (List<ICmObjectId>)args[3]
				};
			}
		}

		/// <summary>An ILcmUI that answers every prompt without user interaction.</summary>
		private sealed class FakeLcmUI : ILcmUI
		{
			public ISynchronizeInvoke SynchronizeInvoke { get; } = new SingleThreadedSynchronizeInvoke();
			public DateTime LastActivityTime => DateTime.Now;
			public bool ConflictingSave() => true;
			public FileSelection ChooseFilesToUse() => FileSelection.OkKeepNewer;
			public bool RestoreLinkedFilesInProjectFolder() => true;
			public YesNoCancel CannotRestoreLinkedFilesToOriginalLocation() => YesNoCancel.OkYes;
			public void DisplayMessage(MessageType type, string message, string caption, string helpTopic) { }
			public void ReportException(Exception error, bool isLethal) { }
			public void ReportDuplicateGuids(string errorText) { }
			public void DisplayCircularRefBreakerReport(string msg, string caption) { }
			public bool Retry(string msg, string caption) => false;
			public bool OfferToRestore(string projectPath, string backupPath) => false;
		}
	}
}
