// Copyright (c) 2026 SIL International
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;

namespace SIL.LCModel.Infrastructure
{
	/// <summary>
	/// Storage for an LCM project that is implemented outside of this library.
	/// Used for projects of type <see cref="BackendProviderType.kExternalStore"/>. LCM loads every object when it opens
	/// the project, and from then on only sends the changes.
	/// </summary>
	/// <remarks>
	/// LCM never calls a store from two threads at once, but the calls can come from different threads.
	/// The store only knows generic objects and fields, so a change to the LCM model needs no change to a store.
	/// </remarks>
	public interface IObjectStore : IDisposable
	{
		/// <summary>
		/// Open the store and keep others from opening it until it's disposed.
		/// </summary>
		/// <param name="path">The project's path (<see cref="IProjectIdentifier.Path"/>).</param>
		/// <param name="create">True to create a store, which must fail if there already is one.</param>
		/// <param name="currentModelVersion">The model version of this LCM, which a new store starts with.</param>
		/// <exception cref="LcmFileLockedException">Someone else has the store open.</exception>
		ObjectStoreHeader Open(string path, bool create, int currentModelVersion);

		/// <summary>
		/// Read all of the objects, in any order. The result must be consistent: every owner and every target of a reference
		/// is one of the objects, and every object is in exactly one owning field of its owner.
		/// </summary>
		IEnumerable<StoredObject> ReadAll();

		/// <summary>
		/// Store the changes, all of them or none. They must be safely stored when this returns.
		/// When it throws, LCM keeps the changes as unsaved, and sends them again with the next save.
		/// </summary>
		void Commit(ObjectStoreCommit commit);
	}

	/// <summary>
	/// Makes the store for a project. Set it as <see cref="LcmSettings.ObjectStoreFactory"/>.
	/// </summary>
	public interface IObjectStoreFactory
	{
		/// <summary>
		/// Make a store, which LCM will open and dispose. It can be called more than once for one project.
		/// </summary>
		IObjectStore Create(IProjectIdentifier projectId);
	}

	/// <summary>
	/// What a store tells about itself when it's opened.
	/// </summary>
	public sealed class ObjectStoreHeader
	{
		/// <summary/>
		public ObjectStoreHeader(int modelVersion, IReadOnlyList<StoredCustomField> customFields)
		{
			ModelVersion = modelVersion;
			CustomFields = customFields ?? throw new ArgumentNullException(nameof(customFields));
		}

		/// <summary>The version of the LCM model that the objects were stored with. LCM migrates older ones.</summary>
		public int ModelVersion { get; }

		/// <summary/>
		public IReadOnlyList<StoredCustomField> CustomFields { get; }
	}

	/// <summary>
	/// The changes of one save.
	/// </summary>
	public sealed class ObjectStoreCommit
	{
		/// <summary/>
		public ObjectStoreCommit(int modelVersion, IReadOnlyCollection<StoredObject> saved, IReadOnlyCollection<Guid> deleted,
			IReadOnlyList<StoredCustomField> customFields)
		{
			ModelVersion = modelVersion;
			Saved = saved ?? throw new ArgumentNullException(nameof(saved));
			Deleted = deleted ?? throw new ArgumentNullException(nameof(deleted));
			CustomFields = customFields;
		}

		/// <summary>The version of the LCM model that all of the project's objects have after this commit.</summary>
		public int ModelVersion { get; }

		/// <summary>
		/// The complete new state of each object that was created or changed. An object that was deleted earlier can come
		/// back, when the user undoes the deletion.
		/// </summary>
		public IReadOnlyCollection<StoredObject> Saved { get; }

		/// <summary>The deleted objects, including everything they owned. Some may never have been stored.</summary>
		public IReadOnlyCollection<Guid> Deleted { get; }

		/// <summary>All of the project's custom fields, or null if they haven't changed.</summary>
		public IReadOnlyList<StoredCustomField> CustomFields { get; }
	}

	/// <summary>
	/// The definition of a custom field.
	/// </summary>
	public sealed class StoredCustomField
	{
		/// <summary>The class that has the field. It identifies the field together with <see cref="Name"/>.</summary>
		public string ClassName { get; set; }
		/// <summary/>
		public string Name { get; set; }
		/// <summary>What the user sees.</summary>
		public string Label { get; set; }
		/// <summary>The name of the type of its data, the same as in a .fwdata file.</summary>
		public string Type { get; set; }
		/// <summary>The class of the objects in the field, or 0.</summary>
		public int DestinationClass { get; set; }
		/// <summary>The writing system, or one of the magic numbers for a set of them.</summary>
		public int WritingSystemSelector { get; set; }
		/// <summary/>
		public string HelpString { get; set; }
		/// <summary>The list that the field's items come from, or an empty guid.</summary>
		public Guid ListRoot { get; set; }
	}

	/// <summary>
	/// An LCM object (CmObject) as a store sees it.
	/// </summary>
	public sealed class StoredObject
	{
		/// <summary/>
		public StoredObject(Guid id, string className, Guid? ownerId, IReadOnlyList<StoredField> fields)
		{
			Id = id;
			ClassName = className ?? throw new ArgumentNullException(nameof(className));
			OwnerId = ownerId;
			Fields = fields ?? throw new ArgumentNullException(nameof(fields));
		}

		/// <summary/>
		public Guid Id { get; }
		/// <summary/>
		public string ClassName { get; }
		/// <summary>The object that has this one in one of its owning fields.</summary>
		public Guid? OwnerId { get; }

		/// <summary>
		/// The fields that have a value, in no particular order. A multilingual field has one item for each writing system,
		/// any other field has one item.
		/// </summary>
		public IReadOnlyList<StoredField> Fields { get; }
	}

	/// <summary>
	/// The kinds of fields that a store needs to treat differently.
	/// </summary>
	public enum StoredFieldKind
	{
		/// <summary>One value, such as a number or a formatted string.</summary>
		Value,
		/// <summary>The text in one writing system of a multilingual field.</summary>
		MultiAlt,
		/// <summary>One owned object.</summary>
		OwningAtomic,
		/// <summary>Owned objects, in order.</summary>
		OwningSequence,
		/// <summary>Owned objects, without an order.</summary>
		OwningCollection,
		/// <summary>One reference.</summary>
		ReferenceAtomic,
		/// <summary>References, in order. The same object can be there more than once.</summary>
		ReferenceSequence,
		/// <summary>References, without an order.</summary>
		ReferenceCollection
	}

	/// <summary>
	/// A field of an object.
	/// </summary>
	public sealed class StoredField
	{
		/// <summary>What the name of a custom field starts with.</summary>
		public const string CustomPrefix = "custom:";

		private static readonly Guid[] s_noTargets = new Guid[0];

		private StoredField(string name, StoredFieldKind kind, string alt, string xml, IReadOnlyList<Guid> targets)
		{
			Name = name ?? throw new ArgumentNullException(nameof(name));
			Kind = kind;
			Alt = alt;
			Xml = xml;
			Targets = targets;
		}

		/// <summary>Make a <see cref="StoredFieldKind.Value"/> field.</summary>
		public static StoredField Value(string name, string xml)
		{
			return new StoredField(name, StoredFieldKind.Value, null, xml ?? throw new ArgumentNullException(nameof(xml)), s_noTargets);
		}

		/// <summary>Make a <see cref="StoredFieldKind.MultiAlt"/> field.</summary>
		public static StoredField MultiAlt(string name, string alt, string xml)
		{
			return new StoredField(name, StoredFieldKind.MultiAlt, alt ?? throw new ArgumentNullException(nameof(alt)),
				xml ?? throw new ArgumentNullException(nameof(xml)), s_noTargets);
		}

		/// <summary>Make a field that owns or refers to other objects.</summary>
		public static StoredField Objects(string name, StoredFieldKind kind, IReadOnlyList<Guid> targets)
		{
			if (kind == StoredFieldKind.Value || kind == StoredFieldKind.MultiAlt)
				throw new ArgumentException("Not a kind of field that has objects.", nameof(kind));
			return new StoredField(name, kind, null, null, targets ?? throw new ArgumentNullException(nameof(targets)));
		}

		/// <summary>The name in the LCM model, or <see cref="CustomPrefix"/> and the name of the custom field.</summary>
		public string Name { get; }
		/// <summary/>
		public StoredFieldKind Kind { get; }
		/// <summary>The writing system's tag. Only for <see cref="StoredFieldKind.MultiAlt"/>.</summary>
		public string Alt { get; }
		/// <summary>
		/// The data, as the XML element that LCM uses for it. A store should treat it as an opaque string. It's always
		/// written the same way, so equal data has equal XML. Null for a field that has objects.
		/// </summary>
		public string Xml { get; }
		/// <summary>The objects that are owned or referred to. Empty for the other kinds.</summary>
		public IReadOnlyList<Guid> Targets { get; }

		/// <summary/>
		public bool IsOwning => Kind == StoredFieldKind.OwningAtomic || Kind == StoredFieldKind.OwningSequence
			|| Kind == StoredFieldKind.OwningCollection;
	}
}
