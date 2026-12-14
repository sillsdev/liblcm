// Copyright (c) 2013-2023 SIL International
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using ProtoBuf;
using SIL.LCModel.DomainServices.DataMigration;
using SIL.LCModel.Utils;
using SIL.PlatformUtilities;
using SIL.Reporting;
using SIL.Threading;

namespace SIL.LCModel.Infrastructure.Impl
{
	/// <summary>
	/// An XML file-based backend provider that allows multiple applications to access the same project
	/// simultaneously. It uses memory mapped files to maintain a shared commit log that all applications
	/// use to update their state to reflect changes made by other applications. The commit log is
	/// implemented as a circular buffer of commit records. A single peer is responsible for updating
	/// the XML file.
	/// </summary>
	internal class SharedXMLBackendProvider : XMLBackendProvider
	{
		internal const int PageSize = 4096;
		private const int CommitLogMetadataFileSize = 1 * PageSize;

		/// <summary>
		/// This mutex synchronizes access to the commit log, its metadata, and the XML file.
		/// </summary>
		private GlobalMutex m_commitLogMutex;
		private MemoryMappedFile m_commitLogMetadata;
		private MemoryMappedFile m_commitLog;
		private readonly Guid m_peerID;
		private readonly Dictionary<int, Process> m_peerProcesses;
		private string m_commitLogDir;
		/// <summary>
		/// Set once this peer has found that another peer's commit is missing from the log. The peer can
		/// no longer reconcile with the other peers, so every later commit throws until the project is reopened.
		/// </summary>
		private bool m_mustReload;

		public SharedXMLBackendProvider(LcmCache cache, IdentityMap identityMap, ICmObjectSurrogateFactory surrogateFactory, IFwMetaDataCacheManagedInternal mdc,
			IDataMigrationManager dataMigrationManager, ILcmUI ui, ILcmDirectories dirs, LcmSettings settings)
			: base(cache, identityMap, surrogateFactory, mdc, dataMigrationManager, ui, dirs, settings)
		{
			m_peerProcesses = new Dictionary<int, Process>();
			m_peerID = Guid.NewGuid();
			if (Platform.IsUnix)
			{
				// /dev/shm is not guaranteed to be available on all systems, so fall back to temp
				m_commitLogDir = Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
			}
		}

		internal int OtherApplicationsConnectedCount
		{
			get
			{
				using (m_commitLogMutex.Lock())
				{
					using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
					{
						CommitLogMetadata metadata = GetMetadata(stream);
						if (CheckExitedPeerProcesses(metadata))
							SaveMetadata(stream, metadata);
						return metadata.Peers.Count - 1;
					}
				}
			}
		}

		protected override int StartupInternal(int currentModelVersion)
		{
			CreateSettingsStores();
			m_commitLogMutex = new GlobalMutex(MutexName);
			bool createdNew;
			using (m_commitLogMutex.InitializeAndLock(out createdNew))
			{
				CreateSharedMemory(createdNew);
				using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
				{
					CommitLogMetadata metadata = null;
					if (!createdNew)
					{
						if (TryGetMetadata(stream, out metadata))
						{
							CheckExitedPeerProcesses(metadata);
							if (m_peerProcesses.Count == 0)
								createdNew = true;
						}
						else
						{
							createdNew = true;
						}
					}

					if (createdNew)
						metadata = new CommitLogMetadata();

					using (Process curProcess = Process.GetCurrentProcess())
						metadata!.Peers[m_peerID] = new CommitLogPeer { ProcessID = curProcess.Id, Generation = metadata.FileGeneration };

					if (metadata.Master == Guid.Empty)
					{
						base.LockProject();
						metadata.Master = m_peerID;
					}

					int startupModelVersion = ReadInSurrogates(currentModelVersion);
					// non-master peers cannot migrate the XML file
					if (startupModelVersion < currentModelVersion && metadata.Master != m_peerID)
						throw new LcmDataMigrationForbiddenException();

					SaveMetadata(stream, metadata);

					return startupModelVersion;
				}
			}
		}

		protected override void OnCacheDisposing(object sender, EventArgs e)
		{
			// we need to shutdown before the rest of the cache disposes because the shutdown might need to access the cache
			ShutdownInternal();
			base.OnCacheDisposing(sender, e);
		}

		protected override void ShutdownInternal()
		{
			if (m_commitLogMutex != null && m_commitLogMetadata != null)
			{
				CompleteAllCommits();
				using (m_commitLogMutex.Lock())
				{
					bool delete = false;
					using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
					{
						CommitLogMetadata metadata;
						if (TryGetMetadata(stream, out metadata))
						{
							if (metadata.Master == m_peerID)
							{
								// commit any unseen foreign changes
								List<ICmObjectSurrogate> foreignNewbies;
								List<ICmObjectSurrogate> foreignDirtballs;
								List<ICmObjectId> foreignGoners;
								if (GetUnseenForeignChanges(metadata, out foreignNewbies, out foreignDirtballs, out foreignGoners))
								{
									var newObjects = new HashSet<ICmObjectOrSurrogate>(foreignNewbies);
									var editedObjects = new HashSet<ICmObjectOrSurrogate>(foreignDirtballs);
									var removedObjects = new HashSet<ICmObjectId>(foreignGoners);

									IEnumerable<CustomFieldInfo> fields;
									if (HaveAnythingToCommit(newObjects, editedObjects, removedObjects, out fields) && (StartupVersionNumber == ModelVersion))
										base.WriteCommitWork(new CommitWork(newObjects, editedObjects, removedObjects, fields));
								}
								// XML file is now totally up-to-date
								metadata.FileGeneration = metadata.CurrentGeneration;
							}
							RemovePeer(metadata, m_peerID);
							delete = Platform.IsUnix && metadata.Peers.Count == 0;
							SaveMetadata(stream, metadata);
						}
					}

					base.UnlockProject();

					m_commitLog.Dispose();
					m_commitLog = null;

					m_commitLogMetadata.Dispose();
					m_commitLogMetadata = null;

					if (delete)
					{
						File.Delete(Path.Combine(m_commitLogDir, CommitLogMetadataName));
						File.Delete(Path.Combine(m_commitLogDir, CommitLogName));
						m_commitLogMutex.Unlink();
					}
				}
			}

			if (m_commitLogMutex != null)
			{
				m_commitLogMutex.Dispose();
				m_commitLogMutex = null;
			}

			if (CommitThread != null)
			{
				CommitThread.Stop();
				CommitThread.Dispose();
				CommitThread = null;
			}

			foreach (Process peerProcess in m_peerProcesses.Values)
				peerProcess.Close();
			m_peerProcesses.Clear();
		}

		protected override void CreateInternal()
		{
			m_commitLogMutex = new GlobalMutex(MutexName);

			using (m_commitLogMutex.InitializeAndLock())
			{
				CreateSharedMemory(true);
				var metadata = new CommitLogMetadata { Master = m_peerID };
				using (Process curProcess = Process.GetCurrentProcess())
					metadata.Peers[m_peerID] = new CommitLogPeer { ProcessID = curProcess.Id, Generation = metadata.FileGeneration };
				using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
				{
					SaveMetadata(stream, metadata);
				}

				base.CreateInternal();
			}
		}

		private static bool TryGetMetadata(MemoryMappedViewStream stream, out CommitLogMetadata metadata)
		{
			stream.Seek(0, SeekOrigin.Begin);
			int length;
			if (Serializer.TryReadLengthPrefix(stream, PrefixStyle.Base128, out length) && length > 0)
			{
				stream.Seek(0, SeekOrigin.Begin);
				metadata = Serializer.DeserializeWithLengthPrefix<CommitLogMetadata>(stream, PrefixStyle.Base128, 1);
				return true;
			}

			metadata = null;
			return false;
		}

		private static CommitLogMetadata GetMetadata(MemoryMappedViewStream stream)
		{
			stream.Seek(0, SeekOrigin.Begin);
			return Serializer.DeserializeWithLengthPrefix<CommitLogMetadata>(stream, PrefixStyle.Base128, 1);
		}

		private static void SaveMetadata(MemoryMappedViewStream stream, CommitLogMetadata metadata)
		{
			stream.Seek(0, SeekOrigin.Begin);
			Serializer.SerializeWithLengthPrefix(stream, metadata, PrefixStyle.Base128, 1);
		}

		private void SaveMetadata(CommitLogMetadata metadata)
		{
			using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
				SaveMetadata(stream, metadata);
		}

		private string MutexName => ProjectId.Name + "_Mutex";

		private string CommitLogName => ProjectId.Name + "_CommitLog";

		private string CommitLogMetadataName => ProjectId.Name + "_CommitLogMetadata";

		private void CreateSharedMemory(bool createdNew)
		{
			m_commitLogMetadata = CreateOrOpen(CommitLogMetadataName, CommitLogMetadataFileSize, createdNew);
			m_commitLog = CreateOrOpen(CommitLogName, m_settings.SharedXMLBackendCommitLogSize, createdNew);
		}

		private MemoryMappedFile CreateOrOpen(string name, long capacity, bool createdNew)
		{
			if (Platform.IsUnix)
			{
				name = Path.Combine(m_commitLogDir, name);
				// delete old file that could be left after a crash
				if (createdNew && File.Exists(name))
					File.Delete(name);

				// Unix supports memory-mapped files only if they are backed by an actual file
				if (!File.Exists(name))
				{
					using (var fs = new FileStream(name, FileMode.CreateNew))
						fs.SetLength(capacity);
				}
				return MemoryMappedFile.CreateFromFile(name);
			}

			return MemoryMappedFile.CreateOrOpen(name, capacity);
		}

		/// <summary>
		/// Checks for peer processes that have exited unexpectedly and update the metadata accordingly.
		/// </summary>
		private bool CheckExitedPeerProcesses(CommitLogMetadata metadata)
		{
			bool changed = false;
			var processesToRemove = new HashSet<Process>(m_peerProcesses.Values);
			foreach (KeyValuePair<Guid, CommitLogPeer> kvp in metadata.Peers.ToArray())
			{
				if (kvp.Key == m_peerID)
					continue;

				Process process;
				if (m_peerProcesses.TryGetValue(kvp.Value.ProcessID, out process))
				{
					if (process.HasExited)
					{
						RemovePeer(metadata, kvp.Key);
						changed = true;
					}
					else
					{
						processesToRemove.Remove(process);
					}
				}
				else
				{
					try
					{
						process = Process.GetProcessById(kvp.Value.ProcessID);
						m_peerProcesses[kvp.Value.ProcessID] = process;
					}
					catch (ArgumentException)
					{
						RemovePeer(metadata, kvp.Key);
						changed = true;
					}
				}
			}

			foreach (Process process in processesToRemove)
			{
				m_peerProcesses.Remove(process.Id);
				process.Close();
			}
			return changed;
		}

		private static void RemovePeer(CommitLogMetadata metadata, Guid peerID)
		{
			metadata.Peers.Remove(peerID);
			if (metadata.Master == peerID)
				metadata.Master = Guid.Empty;
		}

		internal override void LockProject()
		{
			using (m_commitLogMutex.Lock())
			{
				base.LockProject();
				using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
				{
					CommitLogMetadata metadata = GetMetadata(stream);
					if (metadata.Master == Guid.Empty)
					{
						metadata.Master = m_peerID;
						SaveMetadata(stream, metadata);
					}
				}
			}
		}

		internal override void UnlockProject()
		{
			using (m_commitLogMutex.Lock())
			{
				base.UnlockProject();
				using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
				{
					CommitLogMetadata metadata;
					if (TryGetMetadata(stream, out metadata))
					{
						if (metadata.Master == m_peerID)
						{
							metadata.Master = Guid.Empty;
							SaveMetadata(stream, metadata);
						}
					}
				}
			}
		}

		public override bool Commit(HashSet<ICmObjectOrSurrogate> newbies, HashSet<ICmObjectOrSurrogate> dirtballs, HashSet<ICmObjectId> goners)
		{
			using (m_commitLogMutex.Lock())
			{
				if (m_mustReload)
					throw new LcmReloadRequiredException(ReloadRequiredMessage);

				CommitLogMetadata metadata;
				using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
				{
					metadata = GetMetadata(stream);
				}

				List<ICmObjectSurrogate> foreignNewbies;
				List<ICmObjectSurrogate> foreignDirtballs;
				List<ICmObjectId> foreignGoners;
				bool haveForeignChanges;
				try
				{
					haveForeignChanges = GetUnseenForeignChanges(metadata, out foreignNewbies, out foreignDirtballs, out foreignGoners);
				}
				catch (LcmReloadRequiredException e)
				{
					// This peer can never catch up, so it stops holding records in the log for the other peers.
					m_mustReload = true;
					metadata.Peers[m_peerID].Generation = metadata.CurrentGeneration;
					SaveMetadata(metadata);
					Logger.WriteEvent($"Shared XML peer {m_peerID}: {e.Message}");
					throw;
				}
				if (haveForeignChanges)
				{
					// we have now seen every commit generation
					metadata.Peers[m_peerID].Generation = metadata.CurrentGeneration;

					IUnitOfWorkService uowService = ((IServiceLocatorInternal) m_cache.ServiceLocator).UnitOfWorkService;
					IReconcileChanges reconciler = uowService.CreateReconciler(foreignNewbies, foreignDirtballs, foreignGoners);
					if (reconciler.OkToReconcileChanges())
					{
						reconciler.ReconcileForeignChanges();
						if (metadata.Master == m_peerID)
						{
							var newObjects = new HashSet<ICmObjectOrSurrogate>(foreignNewbies);
							var editedObjects = new HashSet<ICmObjectOrSurrogate>(foreignDirtballs);
							var removedObjects = new HashSet<ICmObjectId>(foreignGoners);

							IEnumerable<CustomFieldInfo> fields;
							if (HaveAnythingToCommit(newObjects, editedObjects, removedObjects, out fields) && (StartupVersionNumber == ModelVersion))
								PerformCommit(newObjects, editedObjects, removedObjects, fields);
						}
					}
					else
					{
						uowService.ConflictingChanges(reconciler);
						SaveMetadata(metadata);
						return true;
					}
				}

				CheckExitedPeerProcesses(metadata);
				if (metadata.Master == Guid.Empty)
				{
					// Check if the former master left the commit log and XML file in a consistent state. If not, we can't continue.
					if (metadata.CurrentGeneration != metadata.FileGeneration)
						throw new InvalidOperationException("The commit log and XML file are in an inconsistent state.");
					base.LockProject();
					metadata.Master = m_peerID;
				}

				IEnumerable<CustomFieldInfo> cfiList;
				if (!HaveAnythingToCommit(newbies, dirtballs, goners, out cfiList) && (StartupVersionNumber == ModelVersion))
				{
					SaveMetadata(metadata);
					return true;
				}

				var commitRec = new CommitLogRecord
					{
						Source = m_peerID,
						WriteGeneration = metadata.CurrentGeneration + 1,
						ObjectsDeleted = goners.Select(g => g.Guid).ToList(),
						ObjectsAdded = newbies.Select(n => n.XMLBytes).ToList(),
						ObjectsUpdated = dirtballs.Select(d => d.XMLBytes).ToList()
					};

				using (var buffer = new MemoryStream())
				{
					Serializer.SerializeWithLengthPrefix(buffer, commitRec, PrefixStyle.Base128, 1);
					if (metadata.LogLength + buffer.Length > m_settings.SharedXMLBackendCommitLogSize)
					{
						bool recordLargerThanLog = buffer.Length > m_settings.SharedXMLBackendCommitLogSize;
						string reason = recordLargerThanLog
							? $"The commit ({buffer.Length} bytes) is larger than the whole commit log ({m_settings.SharedXMLBackendCommitLogSize} bytes)."
							: $"The commit log is full ({metadata.LogLength} of {m_settings.SharedXMLBackendCommitLogSize} bytes used, {buffer.Length} needed).";
						if (metadata.Master != m_peerID)
						{
							// Keep what this commit already did to the metadata (foreign changes seen, records purged).
							SaveMetadata(metadata);
							throw new LcmCommitLogFullException(reason + " The changes were not saved.", recordLargerThanLog);
						}
						// The master writes the XML file, so it keeps its commit there and skips only the log record.
						// Other peers find the generation missing from the log and throw LcmReloadRequiredException.
						Logger.WriteEvent($"Shared XML master {m_peerID}: {reason} Generation {commitRec.WriteGeneration} was written only to the XML file; other peers must reload.");
					}
					else
					{
						byte[] bytes = buffer.GetBuffer();
						int commitRecOffset = (metadata.LogOffset + metadata.LogLength) % m_settings.SharedXMLBackendCommitLogSize;
						// check if the record can fit at the end of the commit log. If not, we wrap around to the beginning.
						if (commitRecOffset + buffer.Length > m_settings.SharedXMLBackendCommitLogSize)
						{
							if (metadata.LogLength == 0)
								metadata.LogOffset = 0;
							else
								metadata.Padding = m_settings.SharedXMLBackendCommitLogSize - commitRecOffset;
							metadata.LogLength += metadata.Padding;
							commitRecOffset = 0;
						}
						using (MemoryMappedViewStream stream = m_commitLog.CreateViewStream(commitRecOffset, buffer.Length))
						{
							stream.Write(bytes, 0, (int) buffer.Length);
							metadata.LogLength += (int) buffer.Length;
						}
					}
				}

				if (metadata.Master == m_peerID)
					PerformCommit(newbies, dirtballs, goners, cfiList);

				metadata.CurrentGeneration++;
				// we've seen our own change
				metadata.Peers[m_peerID].Generation = metadata.CurrentGeneration;

				SaveMetadata(metadata);
				return true;
			}
		}

		protected override void WriteCommitWork(CommitWork workItem)
		{
			using (m_commitLogMutex.Lock())
			{
				base.WriteCommitWork(workItem);

				using (MemoryMappedViewStream stream = m_commitLogMetadata.CreateViewStream())
				{
					CommitLogMetadata metadata = GetMetadata(stream);
					metadata.FileGeneration = metadata.Peers[m_peerID].Generation;
					SaveMetadata(stream, metadata);
				}
			}
		}

		/// <summary>
		/// Gets all unseen foreign changes from the commit log. The metadata should be saved after calling this method,
		/// because inactive records might have been purged.
		/// </summary>
		private bool GetUnseenForeignChanges(CommitLogMetadata metadata,
			out List<ICmObjectSurrogate> foreignNewbies,
			out List<ICmObjectSurrogate> foreignDirtballs,
			out List<ICmObjectId> foreignGoners)
		{
			foreignNewbies = new List<ICmObjectSurrogate>();
			foreignDirtballs = new List<ICmObjectSurrogate>();
			foreignGoners = new List<ICmObjectId>();

			int minPeerGeneration = metadata.Peers.Select(p => p.Key == m_peerID ? metadata.CurrentGeneration : p.Value.Generation).Min();
			var unseenCommitRecs = new List<CommitLogRecord>();
			var newerGenerations = new List<int>();

			int bytesRemaining = metadata.LogLength;
			// read all records up to the end of the file or the end of the log, whichever comes first
			int length = Math.Min(metadata.LogLength, m_settings.SharedXMLBackendCommitLogSize - metadata.LogOffset - metadata.Padding);
			bytesRemaining -= ReadUnseenCommitRecords(metadata, minPeerGeneration, metadata.LogOffset, length, unseenCommitRecs, newerGenerations);
			// if there are bytes remaining, it means that we hit the end of the file, so we need to wrap around to the beginning
			if (bytesRemaining > 0)
				bytesRemaining -= ReadUnseenCommitRecords(metadata, minPeerGeneration, 0, bytesRemaining, unseenCommitRecs, newerGenerations);
			Debug.Assert(bytesRemaining == 0);

			// Each generation has exactly one record, and records newer than a peer's generation are never purged.
			// A missing generation means a master could not fit its record in the log and wrote only the XML file.
			if (!IsContiguous(newerGenerations, metadata.Peers[m_peerID].Generation, metadata.CurrentGeneration))
				throw new LcmReloadRequiredException(ReloadRequiredMessage);

			if (unseenCommitRecs.Count == 0)
				return false;

			var idFactory = m_cache.ServiceLocator.GetInstance<ICmObjectIdFactory>();

			var newbies = new Dictionary<Guid, ICmObjectSurrogate>();
			var dirtballs = new Dictionary<Guid, ICmObjectSurrogate>();
			var goners = new HashSet<Guid>();

			var surrogateFactory = m_cache.ServiceLocator.GetInstance<ICmObjectSurrogateFactory>();

			foreach (CommitLogRecord commitRec in unseenCommitRecs)
			{
				if (commitRec.ObjectsDeleted != null)
				{
					foreach (Guid goner in commitRec.ObjectsDeleted)
					{
						// If it was created by a previous foreign change we haven't seen, we can just forget it.
						if (newbies.Remove(goner))
							continue;
						// If it was modified by a previous foreign change we haven't seen, we can forget the modification.
						// (but we still need to know it's gone).
						dirtballs.Remove(goner);
						goners.Add(goner);
					}
				}
				if (commitRec.ObjectsUpdated != null)
				{
					foreach (byte[] dirtballXml in commitRec.ObjectsUpdated)
					{
						ICmObjectSurrogate dirtballSurrogate = surrogateFactory.Create(dirtballXml);
						// This shouldn't be necessary; if a previous foreign transaction deleted it, it
						// should not show up as a dirtball in a later transaction until it has shown up as a newby.
						// goners.Remove(dirtball);
						// If this was previously known as a newby or modified, then to us it still is.
						if (newbies.ContainsKey(dirtballSurrogate.Guid) || dirtballs.ContainsKey(dirtballSurrogate.Guid))
							continue;
						dirtballs[dirtballSurrogate.Guid] = dirtballSurrogate;
					}
				}
				if (commitRec.ObjectsAdded != null)
				{
					foreach (byte[] newbyXml in commitRec.ObjectsAdded)
					{
						ICmObjectSurrogate newObj = surrogateFactory.Create(newbyXml);
						if (goners.Remove(newObj.Guid))
						{
							// an object which an earlier transaction deleted is being re-created.
							// This means that to us, it is a dirtball.
							dirtballs[newObj.Guid] = newObj;
							continue;
						}
						// It shouldn't be in dirtballs; can't be new in one transaction without having been deleted previously.
						// So it really is new.
						newbies[newObj.Guid] = newObj;
					}
				}
				foreignNewbies.AddRange(newbies.Values);
				foreignDirtballs.AddRange(dirtballs.Values);
				foreignGoners.AddRange(from guid in goners select idFactory.FromGuid(guid));
			}
			return true;
		}

		private const string ReloadRequiredMessage =
			"Changes saved by another program are missing from the shared commit log, so this program cannot "
			+ "save or see them. Close and reopen the project to load the current data.";

		/// <summary>
		/// True if <paramref name="generations"/> is exactly the generations after <paramref name="seenGeneration"/>
		/// up to and including <paramref name="currentGeneration"/>, in order.
		/// </summary>
		private static bool IsContiguous(List<int> generations, int seenGeneration, int currentGeneration)
		{
			int expected = seenGeneration + 1;
			foreach (int generation in generations)
			{
				if (generation != expected)
					return false;
				expected++;
			}
			return expected == currentGeneration + 1;
		}

		private int ReadUnseenCommitRecords(CommitLogMetadata metadata, int minPeerGeneration, int startOffset, int length,
			List<CommitLogRecord> unseenCommits, List<int> newerGenerations)
		{
			if (length == 0)
				return 0;

			int generation = metadata.Peers[m_peerID].Generation;
			using (MemoryMappedViewStream stream = m_commitLog.CreateViewStream(startOffset, length))
			{
				while (stream.Position < length)
				{
					long startPos = stream.Position;
					var rec = Serializer.DeserializeWithLengthPrefix<CommitLogRecord>(stream, PrefixStyle.Base128, 1);
					if (rec.WriteGeneration > generation)
						newerGenerations.Add(rec.WriteGeneration);
					if (rec.WriteGeneration > generation && rec.Source != m_peerID)
						unseenCommits.Add(rec);
					// remove the record from the commit log once all peers have seen it and it has been written to disk
					if (rec.WriteGeneration <= minPeerGeneration && rec.WriteGeneration <= metadata.FileGeneration)
					{
						metadata.LogOffset = startOffset + (int) stream.Position;
						metadata.LogLength -= (int) (stream.Position - startPos);
					}
				}
			}

			// if we have read everything to the end of the file, add padding to read length
			if (startOffset + length == m_settings.SharedXMLBackendCommitLogSize - metadata.Padding)
				length += metadata.Padding;

			// check if we've purged all records up to the end of the file. If so, wrap around to the beginning.
			if (metadata.LogOffset == m_settings.SharedXMLBackendCommitLogSize - metadata.Padding)
			{
				metadata.LogOffset = 0;
				metadata.LogLength -= metadata.Padding;
				metadata.Padding = 0;
			}

			return length;
		}

		public override bool RenameDatabase(string sNewProjectName)
		{
			if (OtherApplicationsConnectedCount > 0)
				return false;
			return base.RenameDatabase(sNewProjectName);
		}
	}
}
