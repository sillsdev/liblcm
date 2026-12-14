// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Infrastructure.Impl;
using SIL.LCModel.Utils;
using SIL.Threading;

namespace SIL.LCModel
{
	/// <summary>
	/// What the peers of a shared XML project see when the shared commit log has no room for a save.
	/// Two caches in this process open one project with <see cref="BackendProviderType.kSharedXML"/>
	/// and a small commit log. The first one opened is the master, which writes the .fwdata file.
	/// </summary>
	[TestFixture]
	public class SharedXMLCommitLogFullTests
	{
		private const int LogSize = 16 * 1024;
		private const int SmallResidue = 2 * 1024;
		private const int LargerThanLog = 2 * LogSize;

		private string m_baseDirectory;
		private ILcmDirectories m_directories;
		private readonly List<LcmCache> m_openCaches = new List<LcmCache>();

		[OneTimeSetUp]
		public void FixtureSetup()
		{
			m_baseDirectory = Path.Combine(Path.GetTempPath(), "SharedXmlLogFull_" + Path.GetRandomFileName());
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
			// Dispose in reverse so the master, opened first, shuts down last.
			for (int i = m_openCaches.Count - 1; i >= 0; i--)
				m_openCaches[i].Dispose();
			m_openCaches.Clear();
		}

		/// <summary>
		/// A master save larger than the whole log cannot be logged. A peer that was fully caught up used
		/// to find no unseen records, commit on top, and never learn of the master's change.
		/// </summary>
		[Test]
		public void MasterSaveLargerThanLog_CaughtUpPeerMustReload()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			Guid big = CreateEntry(master, new string('m', LargerThanLog));
			Save(master);
			CreateEntry(peer, "small");

			Assert.That(() => Save(peer), Throws.TypeOf<LcmReloadRequiredException>());
			Assert.That(peer.ServiceLocator.ObjectRepository.IsValidObjectId(big), Is.False);
			Assert.That(() => Save(peer), Throws.TypeOf<LcmReloadRequiredException>(),
				"A peer that missed a change keeps refusing to save until it reloads.");
			Assert.That(WaitFor(() => File.ReadAllText(fwdata).Contains(big.ToString())), Is.True,
				"The master still writes its change to the file.");
		}

		/// <summary>
		/// A peer that never saves pins every record after its generation, so the master's saves fill the
		/// log. The idle peer must be told to reload, and it must stop pinning the log.
		/// </summary>
		[Test]
		public void IdlePeerPinsLog_MasterKeepsSaving_PeerMustReload()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			var entries = new List<Guid>();
			for (int i = 0; i < 2 * LogSize / SmallResidue; i++)
			{
				entries.Add(CreateEntry(master, new string('m', SmallResidue)));
				Save(master);
			}
			CreateEntry(peer, "small");

			Assert.That(() => Save(peer), Throws.TypeOf<LcmReloadRequiredException>());
			CommitLogMetadata metadata = ReadMetadata(peer);
			Assert.That(metadata.Peers[PeerId(peer)].Generation, Is.EqualTo(metadata.CurrentGeneration),
				"The peer that must reload no longer holds records in the log.");
			Guid last = entries[entries.Count - 1];
			Assert.That(WaitFor(() => File.ReadAllText(fwdata).Contains(last.ToString())), Is.True,
				"The master wrote every save to the file.");
		}

		/// <summary>
		/// A non-master whose save does not fit gets a specific exception, keeps its changes, and can save
		/// once the master has caught up and the log has room again.
		/// </summary>
		[Test]
		public void PeerSaveDoesNotFit_ThrowsLogFull_AndSucceedsLater()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			LcmCommitLogFullException full = null;
			for (int i = 0; i < 2 * LogSize / SmallResidue && full == null; i++)
			{
				CreateEntry(peer, new string('p', SmallResidue));
				try { Save(peer); }
				catch (LcmCommitLogFullException e) { full = e; }
			}

			Assert.That(full, Is.Not.Null, "The idle master pins the log until the peer's save no longer fits.");
			Assert.That(full.RecordLargerThanLog, Is.False);
			Assert.That(UndoStackManager(peer).HasUnsavedChanges, Is.True, "The peer keeps the change it could not save.");

			Save(master);
			Assert.That(WaitFor(() => TrySave(peer)), Is.True, "Once the master has caught up, the log has room.");
		}

		/// <summary>
		/// A non-master save larger than the whole log can never be logged, and says so.
		/// </summary>
		[Test]
		public void PeerSaveLargerThanLog_ThrowsLogFull()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata);
			LcmCache peer = Open(fwdata);

			CreateEntry(peer, new string('p', LargerThanLog));

			var full = Assert.Throws<LcmCommitLogFullException>(() => Save(peer));
			Assert.That(full.RecordLargerThanLog, Is.True);
			Save(master);
		}

		private string CreateProject()
		{
			string name = "SharedLogFull" + Guid.NewGuid().ToString("N").Substring(0, 8);
			return LcmCache.CreateNewLangProj(new DummyProgressDlg(), name, m_directories,
				new SingleThreadedSynchronizeInvoke());
		}

		private LcmCache Open(string fwdata)
		{
			// Every peer must map the log with the same size.
			var settings = new LcmSettings { SharedXMLBackendCommitLogSize = LogSize };
			var cache = LcmCache.CreateCacheFromExistingData(new TestProjectId(BackendProviderType.kSharedXML, fwdata),
				"en", new BusyLcmUI(), m_directories, settings, new DummyProgressDlg());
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

		private static void Save(LcmCache cache) => UndoStackManager(cache).Save();

		private static bool TrySave(LcmCache cache)
		{
			try
			{
				Save(cache);
				return true;
			}
			catch (LcmCommitLogFullException)
			{
				return false;
			}
		}

		private static IUndoStackManager UndoStackManager(LcmCache cache) =>
			cache.ServiceLocator.GetInstance<IUndoStackManager>();

		private static SharedXMLBackendProvider Provider(LcmCache cache) =>
			(SharedXMLBackendProvider)cache.ServiceLocator.GetInstance<IDataSetup>();

		private static Guid PeerId(LcmCache cache) =>
			(Guid)typeof(SharedXMLBackendProvider).GetField("m_peerID", BindingFlags.Instance | BindingFlags.NonPublic)
				.GetValue(Provider(cache));

		private static CommitLogMetadata ReadMetadata(LcmCache cache)
		{
			SharedXMLBackendProvider provider = Provider(cache);
			const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
			var mutex = (GlobalMutex)typeof(SharedXMLBackendProvider).GetField("m_commitLogMutex", flags).GetValue(provider);
			var metadataFile = (MemoryMappedFile)typeof(SharedXMLBackendProvider).GetField("m_commitLogMetadata", flags).GetValue(provider);
			using (mutex.Lock())
			using (MemoryMappedViewStream stream = metadataFile.CreateViewStream())
			{
				return (CommitLogMetadata)typeof(SharedXMLBackendProvider)
					.GetMethod("GetMetadata", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { stream });
			}
		}

		private static bool WaitFor(Func<bool> condition, int timeoutMs = 8000)
		{
			var watch = Stopwatch.StartNew();
			while (watch.ElapsedMilliseconds < timeoutMs)
			{
				if (condition())
					return true;
				Thread.Sleep(100);
			}
			return condition();
		}

		/// <summary>An ILcmUI that always reports user activity, so autosave stays out of the way.</summary>
		private sealed class BusyLcmUI : ILcmUI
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
