// Copyright (c) 2026 SIL International
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SIL.LCModel.DomainServices.DataMigration;
using SIL.LCModel.Utils;
using SIL.Lexicon;

namespace SIL.LCModel.Infrastructure.Impl
{
	/// <summary>
	/// A subclass of the BackendProvider which keeps the project in an <see cref="IObjectStore"/>.
	/// Unlike the XML ones it saves on the calling thread, so a save that fails is reported to the caller, and the changes
	/// stay unsaved.
	/// </summary>
	internal sealed class ExternalBackendProvider : BackendProvider
	{
		private IObjectStore m_store;
		private ISettingsStore m_projectSettingsStore = new MemorySettingsStore();
		private ISettingsStore m_userSettingsStore = new MemorySettingsStore();
		// True until they are stored. HaveAnythingToCommit only reports a change once, even if storing it then fails.
		private bool m_customFieldsChanged;

		/// <summary>
		/// Constructor.
		/// </summary>
		public ExternalBackendProvider(LcmCache cache, IdentityMap identityMap, ICmObjectSurrogateFactory surrogateFactory,
			IFwMetaDataCacheManagedInternal mdc, IDataMigrationManager dataMigrationManager, ILcmUI ui, ILcmDirectories dirs, LcmSettings settings)
			: base(cache, identityMap, surrogateFactory, mdc, dataMigrationManager, ui, dirs, settings)
		{
		}

		/// <summary>
		/// Start the BEP.
		/// </summary>
		/// <param name="currentModelVersion">The current model version.</param>
		/// <returns>The data store's current version number.</returns>
		protected override int StartupInternal(int currentModelVersion)
		{
			CreateSettingsStores();
			var header = OpenStore(false);
			if (header.ModelVersion > currentModelVersion)
				return header.ModelVersion; // The caller refuses it, and this version may not know all of its classes.

			RegisterOriginalCustomProperties(header.CustomFields.Select(ToCustomFieldInfo).ToList(), header.ModelVersion);
			foreach (var obj in m_store.ReadAll())
			{
				var surrogate = m_surrogateFactory.Create(obj.Id, obj.ClassName, StoredObjectConverter.ToXml(obj));
				if (header.ModelVersion == currentModelVersion)
					RegisterInactiveSurrogate(surrogate);
				else
					RegisterSurrogateForConversion(surrogate);
			}
			return header.ModelVersion;
		}

		/// <summary>
		/// Shutdown the BEP.
		/// </summary>
		protected override void ShutdownInternal()
		{
			m_store?.Dispose();
			m_store = null;
		}

		/// <summary>
		/// Create a LangProject with the BEP.
		/// </summary>
		protected override void CreateInternal()
		{
			if (!string.IsNullOrEmpty(ProjectId.ProjectFolder))
				Directory.CreateDirectory(ProjectId.ProjectFolder);
			CreateSettingsStores();
			OpenStore(true);
		}

		/// <summary>
		/// Update the version number.
		/// </summary>
		protected override void UpdateVersionNumber()
		{
			m_store.Commit(new ObjectStoreCommit(ModelVersion, new StoredObject[0], new Guid[0], null));
		}

		/// <summary>
		/// Update the backend store.
		/// </summary>
		/// <param name="newbies">The newly created objects</param>
		/// <param name="dirtballs">The recently modified objects</param>
		/// <param name="goners">The recently deleted objects</param>
		public override bool Commit(HashSet<ICmObjectOrSurrogate> newbies, HashSet<ICmObjectOrSurrogate> dirtballs, HashSet<ICmObjectId> goners)
		{
			var needsCommit = HaveAnythingToCommit(newbies, dirtballs, goners, out bool customFieldsChanged, out var customFields);
			m_customFieldsChanged |= customFieldsChanged;
			if (!needsCommit && !m_customFieldsChanged)
				return true;

			var converter = new StoredObjectConverter((IFwMetaDataCacheManaged) m_mdcInternal);
			m_store.Commit(new ObjectStoreCommit(
				ModelVersion,
				newbies.Concat(dirtballs).Select(obj => converter.FromXml(obj.XMLBytes)).ToList(),
				goners.Select(goner => goner.Guid).ToList(),
				m_customFieldsChanged ? customFields.Select(ToStoredCustomField).ToList() : null));
			m_customFieldsChanged = false;

			return base.Commit(newbies, dirtballs, goners);
		}

		/// <summary>
		/// Rename the database, which means renaming the files, and the project's folder if it's in the usual place.
		/// </summary>
		public override bool RenameDatabase(string sNewBasename)
		{
			var oldFolder = ProjectId.ProjectFolder;
			var oldPath = ProjectId.Path;
			var moveFolder = Path.GetDirectoryName(oldFolder) == m_dirs.ProjectsDirectory;
			var newFolder = moveFolder ? Path.Combine(m_dirs.ProjectsDirectory, sNewBasename) : oldFolder;
			var newPath = Path.Combine(newFolder, sNewBasename + Path.GetExtension(oldPath));
			if (moveFolder ? FileUtils.NonEmptyDirectoryExists(newFolder) : File.Exists(newPath))
				return false; // The destination already exists.

			var pathInNewFolder = Path.Combine(newFolder, Path.GetFileName(oldPath));
			ShutdownInternal();
			try
			{
				if (moveFolder)
					Directory.Move(oldFolder, newFolder);
				File.Move(pathInNewFolder, newPath);
				ProjectId.Path = newPath;
				OpenStore(false);
				m_stopLoadDomain = true;
				return true;
			}
			catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
			{
				// Go back, because without a store nothing could be saved any more.
				if (File.Exists(newPath))
					File.Move(newPath, pathInNewFolder);
				if (moveFolder && !Directory.Exists(oldFolder))
					Directory.Move(newFolder, oldFolder);
				ProjectId.Path = oldPath;
				OpenStore(false);
				return false;
			}
		}

		public override ISettingsStore ProjectSettingsStore => m_projectSettingsStore;

		public override ISettingsStore UserSettingsStore => m_userSettingsStore;

		private ObjectStoreHeader OpenStore(bool create)
		{
			if (m_settings.ObjectStoreFactory == null)
			{
				throw new InvalidOperationException($"A project of type {BackendProviderType.kExternalStore} needs " +
					$"{nameof(LcmSettings)}.{nameof(LcmSettings.ObjectStoreFactory)}.");
			}
			m_store = m_settings.ObjectStoreFactory.Create(ProjectId);
			return m_store.Open(ProjectId.Path, create, ModelVersion);
		}

		private void CreateSettingsStores()
		{
			if (UseMemoryWritingSystemManager || string.IsNullOrEmpty(ProjectId.ProjectFolder))
				return;

			Directory.CreateDirectory(LexiconSettingsFileHelper.GetSharedSettingsPath(ProjectId.ProjectFolder));
			m_projectSettingsStore = new FileSettingsStore(LexiconSettingsFileHelper.GetProjectLexiconSettingsPath(ProjectId.ProjectFolder));
			m_userSettingsStore = new FileSettingsStore(LexiconSettingsFileHelper.GetUserLexiconSettingsPath(ProjectId.ProjectFolder));
		}

		private static CustomFieldInfo ToCustomFieldInfo(StoredCustomField field)
		{
			return new CustomFieldInfo
			{
				m_classname = field.ClassName,
				m_fieldname = field.Name,
				Label = field.Label,
				m_fieldType = GetFlidTypeFromString(field.Type),
				m_destinationClass = field.DestinationClass,
				m_fieldWs = field.WritingSystemSelector,
				m_fieldHelp = field.HelpString,
				m_fieldListRoot = field.ListRoot
			};
		}

		private static StoredCustomField ToStoredCustomField(CustomFieldInfo field)
		{
			return new StoredCustomField
			{
				ClassName = field.m_classname,
				Name = field.m_fieldname,
				Label = field.Label,
				Type = GetFlidTypeAsString(field.m_fieldType),
				DestinationClass = field.m_destinationClass,
				WritingSystemSelector = field.m_fieldWs,
				HelpString = field.m_fieldHelp,
				ListRoot = field.m_fieldListRoot
			};
		}
	}
}
