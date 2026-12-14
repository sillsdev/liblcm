// Copyright (c) 2026 SIL Global
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using SIL.LCModel.Utils;

namespace SIL.LCModel.Infrastructure.Impl
{
	/// <summary>
	/// Tests the autosave timer in <see cref="UnitOfWorkService"/>: how it hands the save to the UI's
	/// marshaling target, and how quickly a peer of the shared XML backend pulls other peers' commits.
	/// Two caches in this process open one project with <see cref="BackendProviderType.kSharedXML"/>.
	/// </summary>
	[TestFixture]
	public class UnitOfWorkServiceAutosaveTests
	{
		private string m_baseDirectory;
		private ILcmDirectories m_directories;
		private readonly List<LcmCache> m_openCaches = new List<LcmCache>();

		[OneTimeSetUp]
		public void FixtureSetup()
		{
			m_baseDirectory = Path.Combine(Path.GetTempPath(), "AutosaveTests_" + Path.GetRandomFileName());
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
		/// A target that accepts work and never runs it receives one dispatch, not one per tick,
		/// and the stall is logged once.
		/// </summary>
		[Test]
		public void TargetThatNeverRuns_HoldsOneDispatchAndLogsTheStallOnce()
		{
			string fwdata = CreateProject();
			var deadInvoke = new NeverRunsSynchronizeInvoke();
			LcmCache cache = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = deadInvoke, Idle = true });
			RecordingLogger logger = InjectLogger(cache);
			Uow(cache).StalledDispatchTimeout = TimeSpan.FromSeconds(1.5);

			CreateEntry(cache, "unsaved");
			ExpireAutosaveThrottle(cache);
			Thread.Sleep(6000);

			Assert.That(deadInvoke.QueuedCount, Is.EqualTo(1), "Ticks must not pile up work on a target that never runs it.");
			Assert.That(logger.Count(m => m.Contains("has not run")), Is.EqualTo(1), "The stall is logged once.");
			Assert.That(Uow(cache).HasUnsavedChanges, Is.True);
		}

		/// <summary>
		/// When the host's SynchronizeInvoke changes from a dead target to a live one, autosave resumes.
		/// </summary>
		[Test]
		public void TargetChangesFromDeadToLive_AutosaveResumes()
		{
			string fwdata = CreateProject();
			var deadInvoke = new NeverRunsSynchronizeInvoke();
			var ui = new FakeLcmUI { SynchronizeInvoke = deadInvoke, Idle = true };
			LcmCache cache = Open(fwdata, ui);
			Uow(cache).StalledDispatchTimeout = TimeSpan.FromSeconds(1.5);

			CreateEntry(cache, "unsaved");
			ExpireAutosaveThrottle(cache);
			Assert.That(WaitFor(() => deadInvoke.QueuedCount > 0), Is.True, "The timer handed the save to the dead target.");

			ui.SynchronizeInvoke = new RunsOnCallerSynchronizeInvoke();

			Assert.That(WaitFor(() => !Uow(cache).HasUnsavedChanges), Is.True, "Autosave resumed on the live target.");
		}

		/// <summary>
		/// A target whose BeginInvoke throws (a disposed window) is logged and retried, not silently dropped.
		/// </summary>
		[Test]
		public void TargetThatThrows_IsLoggedAndRetried()
		{
			string fwdata = CreateProject();
			var throwing = new ThrowingSynchronizeInvoke();
			LcmCache cache = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = throwing, Idle = true });
			RecordingLogger logger = InjectLogger(cache);

			CreateEntry(cache, "unsaved");
			ExpireAutosaveThrottle(cache);

			Assert.That(WaitFor(() => throwing.CallCount >= 2), Is.True, "Each tick tries the target again.");
			Assert.That(logger.Any(m => m.Contains(nameof(InvalidOperationException))), Is.True,
				"The failed dispatch is logged.");
		}

		/// <summary>
		/// A peer whose UI always reports activity receives a foreign commit within the foreign-change cap,
		/// not after the 5-minute fallback.
		/// </summary>
		[Test]
		public void AlwaysActiveUi_ReceivesForeignCommitWithinCap()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = new RunsOnCallerSynchronizeInvoke(), Idle = false });
			LcmCache peer = Open(fwdata, new FakeLcmUI());
			Uow(master).ForeignChangesMaxWait = TimeSpan.FromSeconds(2);
			Uow(master).ForeignChangesMinInterval = TimeSpan.Zero;
			SetLastSave(master, DateTime.Now);

			Guid fromPeer = CreateEntry(peer, "from-peer");
			Save(peer);

			Assert.That(WaitFor(() => IsValid(master, fromPeer)), Is.True, "The busy master pulled the peer's commit.");
		}

		/// <summary>
		/// An idle peer pulls a foreign commit without waiting out the 10-second throttle after its own save.
		/// </summary>
		[Test]
		public void IdleUi_ReceivesForeignCommitWithoutTenSecondThrottle()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = new RunsOnCallerSynchronizeInvoke(), Idle = true });
			LcmCache peer = Open(fwdata, new FakeLcmUI());
			Uow(master).ForeignChangesMinInterval = TimeSpan.Zero;
			SetLastSave(master, DateTime.Now);

			Guid fromPeer = CreateEntry(peer, "from-peer");
			Save(peer);

			Assert.That(WaitFor(() => IsValid(master, fromPeer), 5000), Is.True, "The idle master pulled the peer's commit.");
		}

		/// <summary>
		/// A target that runs the work inline on the timer thread keeps the old cadence: pulling foreign
		/// commits there would run reconciliation concurrently with the consumer's own work.
		/// </summary>
		[Test]
		public void InlineTarget_AlwaysActiveUi_DoesNotPullEarly()
		{
			string fwdata = CreateProject();
			LcmCache master = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = new SingleThreadedSynchronizeInvoke(), Idle = false });
			LcmCache peer = Open(fwdata, new FakeLcmUI());
			Uow(master).ForeignChangesMaxWait = TimeSpan.FromSeconds(1);
			Uow(master).ForeignChangesMinInterval = TimeSpan.Zero;
			SetLastSave(master, DateTime.Now);

			Guid fromPeer = CreateEntry(peer, "from-peer");
			Save(peer);
			Thread.Sleep(4000);

			Assert.That(IsValid(master, fromPeer), Is.False);
		}

		/// <summary>Control: a live marshaling target autosaves once the throttle has passed.</summary>
		[Test]
		public void LiveTarget_Autosaves()
		{
			string fwdata = CreateProject();
			LcmCache cache = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = new RunsOnCallerSynchronizeInvoke(), Idle = true });

			CreateEntry(cache, "unsaved");
			ExpireAutosaveThrottle(cache);

			Assert.That(WaitFor(() => !Uow(cache).HasUnsavedChanges), Is.True);
		}

		/// <summary>Control: a target that does not require marshaling autosaves inline on the timer thread.</summary>
		[Test]
		public void InlineTarget_Autosaves()
		{
			string fwdata = CreateProject();
			LcmCache cache = Open(fwdata, new FakeLcmUI { SynchronizeInvoke = new SingleThreadedSynchronizeInvoke(), Idle = true });

			CreateEntry(cache, "unsaved");
			ExpireAutosaveThrottle(cache);

			Assert.That(WaitFor(() => !Uow(cache).HasUnsavedChanges), Is.True);
		}

		private string CreateProject()
		{
			string name = "Autosave" + Guid.NewGuid().ToString("N").Substring(0, 8);
			return LcmCache.CreateNewLangProj(new DummyProgressDlg(), name, m_directories,
				new SingleThreadedSynchronizeInvoke());
		}

		private LcmCache Open(string fwdata, ILcmUI ui)
		{
			var cache = LcmCache.CreateCacheFromExistingData(new TestProjectId(BackendProviderType.kSharedXML, fwdata),
				"en", ui, m_directories, new LcmSettings(), new DummyProgressDlg());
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

		private static bool IsValid(LcmCache cache, Guid guid) =>
			cache.ServiceLocator.ObjectRepository.IsValidObjectId(guid);

		private static void Save(LcmCache cache) => Uow(cache).Save();

		private static UnitOfWorkService Uow(LcmCache cache) =>
			(UnitOfWorkService)cache.ServiceLocator.GetInstance<IUndoStackManager>();

		private static void ExpireAutosaveThrottle(LcmCache cache) => SetLastSave(cache, DateTime.MinValue);

		private static void SetLastSave(LcmCache cache, DateTime value) =>
			typeof(UnitOfWorkService).GetField("m_lastSave", BindingFlags.Instance | BindingFlags.NonPublic)
				.SetValue(Uow(cache), value);

		// A real cache has a logger only when LCM_TransactionLogPath is set, so the tests supply one.
		private static RecordingLogger InjectLogger(LcmCache cache)
		{
			var logger = new RecordingLogger();
			typeof(UnitOfWorkService).GetField("m_logger", BindingFlags.Instance | BindingFlags.NonPublic)
				.SetValue(Uow(cache), logger);
			return logger;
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

		private sealed class RecordingLogger : ITransactionLogger, IEnumerable<string>
		{
			private readonly ConcurrentQueue<string> m_messages = new ConcurrentQueue<string>();

			public void AddBreadCrumb(string description) => m_messages.Enqueue(description);

			public IEnumerator<string> GetEnumerator() => m_messages.GetEnumerator();

			System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
		}

		/// <summary>An ILcmUI whose marshaling target and idle state each test sets.</summary>
		private sealed class FakeLcmUI : ILcmUI
		{
			private volatile ISynchronizeInvoke m_synchronizeInvoke = new SingleThreadedSynchronizeInvoke();

			public ISynchronizeInvoke SynchronizeInvoke
			{
				get => m_synchronizeInvoke;
				set => m_synchronizeInvoke = value;
			}

			/// <summary>True reports no user activity; false reports activity right now, as a headless UI does.</summary>
			public bool Idle { get; set; }

			public DateTime LastActivityTime => Idle ? DateTime.MinValue : DateTime.Now;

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

		/// <summary>Accepts work and never runs it, like a window whose thread has stopped pumping messages.</summary>
		private sealed class NeverRunsSynchronizeInvoke : ISynchronizeInvoke
		{
			private int m_queuedCount;

			public int QueuedCount => Volatile.Read(ref m_queuedCount);

			public bool InvokeRequired => true;

			public IAsyncResult BeginInvoke(Delegate method, object[] args)
			{
				Interlocked.Increment(ref m_queuedCount);
				return null;
			}

			public object EndInvoke(IAsyncResult result) => throw new NotSupportedException();

			public object Invoke(Delegate method, object[] args) => throw new NotSupportedException();
		}

		/// <summary>Refuses work, like a window whose handle has been destroyed.</summary>
		private sealed class ThrowingSynchronizeInvoke : ISynchronizeInvoke
		{
			private int m_callCount;

			public int CallCount => Volatile.Read(ref m_callCount);

			public bool InvokeRequired => true;

			public IAsyncResult BeginInvoke(Delegate method, object[] args)
			{
				Interlocked.Increment(ref m_callCount);
				throw new InvalidOperationException("The window handle has been destroyed.");
			}

			public object EndInvoke(IAsyncResult result) => throw new NotSupportedException();

			public object Invoke(Delegate method, object[] args) => throw new NotSupportedException();
		}

		/// <summary>Runs the work on the calling (timer) thread, like a live UI target that returns promptly.</summary>
		private sealed class RunsOnCallerSynchronizeInvoke : ISynchronizeInvoke
		{
			public bool InvokeRequired => true;

			public IAsyncResult BeginInvoke(Delegate method, object[] args)
			{
				method.DynamicInvoke(args);
				return null;
			}

			public object EndInvoke(IAsyncResult result) => null;

			public object Invoke(Delegate method, object[] args) => method.DynamicInvoke(args);
		}
	}
}
