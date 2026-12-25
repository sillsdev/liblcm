// Copyright (c) 2026 SIL International
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;

namespace SIL.LCModel.Infrastructure.Impl
{
	/// <summary>
	/// The projects of <see cref="InMemoryObjectStore"/>. The file at the project's path only has the key of the project here,
	/// so a project can be renamed by moving the file.
	/// </summary>
	internal sealed class InMemoryObjectStoreFactory : IObjectStoreFactory
	{
		internal sealed class Project
		{
			public int ModelVersion;
			public IReadOnlyList<StoredCustomField> CustomFields = new StoredCustomField[0];
			public readonly Dictionary<Guid, StoredObject> Objects = new Dictionary<Guid, StoredObject>();
			public readonly List<ObjectStoreCommit> Commits = new List<ObjectStoreCommit>();
			public bool IsOpen;
			public Exception FailNextCommit;
		}

		private readonly Dictionary<string, Project> m_projects = new Dictionary<string, Project>();

		public Project Get(string path)
		{
			return m_projects[File.ReadAllText(path)];
		}

		public Project Add(string path, int modelVersion)
		{
			if (File.Exists(path))
				throw new InvalidOperationException(path + " already exists.");
			var key = Guid.NewGuid().ToString();
			File.WriteAllText(path, key);
			var project = new Project { ModelVersion = modelVersion };
			m_projects.Add(key, project);
			return project;
		}

		public IObjectStore Create(IProjectIdentifier projectId)
		{
			return new InMemoryObjectStore(this);
		}
	}

	/// <summary>
	/// The simplest store that does what <see cref="IObjectStore"/> says. It also checks that LCM does its part: the
	/// project is consistent after each commit.
	/// </summary>
	internal sealed class InMemoryObjectStore : IObjectStore
	{
		private readonly InMemoryObjectStoreFactory m_factory;
		private InMemoryObjectStoreFactory.Project m_project;

		public InMemoryObjectStore(InMemoryObjectStoreFactory factory)
		{
			m_factory = factory;
		}

		public ObjectStoreHeader Open(string path, bool create, int currentModelVersion)
		{
			var project = create ? m_factory.Add(path, currentModelVersion) : m_factory.Get(path);
			if (project.IsOpen)
				throw new LcmFileLockedException(path);
			project.IsOpen = true;
			m_project = project;
			return new ObjectStoreHeader(project.ModelVersion, project.CustomFields);
		}

		public IEnumerable<StoredObject> ReadAll()
		{
			return m_project.Objects.Values;
		}

		public void Commit(ObjectStoreCommit commit)
		{
			if (m_project.FailNextCommit != null)
			{
				var failure = m_project.FailNextCommit;
				m_project.FailNextCommit = null;
				throw failure;
			}

			m_project.Commits.Add(commit);
			m_project.ModelVersion = commit.ModelVersion;
			if (commit.CustomFields != null)
				m_project.CustomFields = commit.CustomFields;
			foreach (var id in commit.Deleted)
				m_project.Objects.Remove(id);
			foreach (var obj in commit.Saved)
				m_project.Objects[obj.Id] = obj;
			CheckConsistent();
		}

		private void CheckConsistent()
		{
			var owners = new Dictionary<Guid, Guid>();
			foreach (var obj in m_project.Objects.Values)
			{
				foreach (var field in obj.Fields)
				{
					foreach (var target in field.Targets)
					{
						Assert.That(m_project.Objects.ContainsKey(target), Is.True,
							$"{obj.ClassName}.{field.Name} has an object that isn't stored");
						if (field.IsOwning)
							owners.Add(target, obj.Id);
					}
				}
			}
			foreach (var obj in m_project.Objects.Values)
			{
				Assert.That(obj.OwnerId, Is.EqualTo(owners.TryGetValue(obj.Id, out var owner) ? owner : (Guid?) null),
					$"The owner of a {obj.ClassName}");
			}
		}

		public void Dispose()
		{
			if (m_project != null)
				m_project.IsOpen = false;
			m_project = null;
		}
	}
}
