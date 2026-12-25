// Copyright (c) 2026 SIL International
// This software is licensed under the LGPL, version 2.1 or later
// (http://www.gnu.org/licenses/lgpl-2.1.html)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using SIL.LCModel.Core.Cellar;

namespace SIL.LCModel.Infrastructure.Impl
{
	/// <summary>
	/// Converts between the XML of an object (an 'rt' element) and a <see cref="StoredObject"/>.
	/// </summary>
	internal sealed class StoredObjectConverter
	{
		private const string Custom = "Custom";

		private static readonly XmlWriterSettings s_writerSettings = new XmlWriterSettings
		{
			OmitXmlDeclaration = true,
			ConformanceLevel = ConformanceLevel.Fragment,
			// Anything else would change line breaks in the text.
			NewLineHandling = NewLineHandling.Entitize
		};

		private readonly IFwMetaDataCacheManaged m_mdc;
		private readonly Dictionary<Tuple<string, string>, StoredFieldKind> m_kinds =
			new Dictionary<Tuple<string, string>, StoredFieldKind>();

		/// <summary>
		/// Use a new instance after custom fields have changed.
		/// </summary>
		public StoredObjectConverter(IFwMetaDataCacheManaged mdc)
		{
			m_mdc = mdc ?? throw new ArgumentNullException(nameof(mdc));
		}

		/// <summary>
		/// Convert the XML of an object. The XML must be of the current model version.
		/// </summary>
		public StoredObject FromXml(byte[] xml)
		{
			XElement rt;
			using (var reader = XmlReader.Create(new MemoryStream(xml, false)))
				rt = XElement.Load(reader, LoadOptions.PreserveWhitespace);
			Normalize(rt);

			var id = new Guid(rt.Attribute("guid").Value);
			var className = rt.Attribute("class").Value;
			var owner = rt.Attribute("ownerguid")?.Value;

			var fields = new List<StoredField>();
			var names = new HashSet<string>();
			foreach (var element in rt.Elements())
			{
				var isCustom = element.Name.LocalName == Custom;
				var modelName = isCustom ? element.Attribute("name").Value : element.Name.LocalName;
				var name = isCustom ? StoredField.CustomPrefix + modelName : modelName;
				if (!names.Add(name))
					throw new InvalidDataException($"The {className} {id} has the field {name} more than once.");

				var kind = GetKind(className, modelName, id);
				switch (kind)
				{
					case StoredFieldKind.Value:
						fields.Add(StoredField.Value(name, ToString(element)));
						break;
					case StoredFieldKind.MultiAlt:
						var alts = new HashSet<string>();
						foreach (var alt in element.Elements())
						{
							var ws = alt.Attribute("ws")?.Value ?? string.Empty;
							// LCM too only uses the first one when a writing system is there twice.
							if (alts.Add(ws))
								fields.Add(StoredField.MultiAlt(name, ws, ToString(alt)));
						}
						break;
					default:
						var targets = element.Elements("objsur").Select(objsur => new Guid(objsur.Attribute("guid").Value));
						if (kind != StoredFieldKind.ReferenceSequence)
							targets = targets.Distinct();
						var list = targets.ToArray();
						if (list.Length > 0)
							fields.Add(StoredField.Objects(name, kind, list));
						break;
				}
			}
			return new StoredObject(id, className, owner == null ? (Guid?) null : new Guid(owner), fields);
		}

		/// <summary>
		/// Make the XML of an object. This doesn't need the model, so it also works for an object of an older version.
		/// </summary>
		public static byte[] ToXml(StoredObject obj)
		{
			var xml = new StringBuilder();
			xml.Append("<rt guid=\"").Append(obj.Id.ToString("D")).Append("\" class=\"").Append(obj.ClassName).Append('"');
			if (obj.OwnerId != null)
				xml.Append(" ownerguid=\"").Append(obj.OwnerId.Value.ToString("D")).Append('"');
			xml.Append('>');

			Dictionary<string, List<StoredField>> multilingual = null;
			foreach (var field in obj.Fields)
			{
				switch (field.Kind)
				{
					case StoredFieldKind.Value:
						xml.Append(field.Xml); // The whole element, with its name.
						break;
					case StoredFieldKind.MultiAlt:
						if (multilingual == null)
							multilingual = new Dictionary<string, List<StoredField>>();
						if (!multilingual.TryGetValue(field.Name, out var alternatives))
							multilingual.Add(field.Name, alternatives = new List<StoredField>());
						alternatives.Add(field);
						break;
					default:
						AppendStart(xml, field.Name);
						foreach (var target in field.Targets)
						{
							xml.Append("<objsur guid=\"").Append(target.ToString("D")).Append("\" t=\"")
								.Append(field.IsOwning ? 'o' : 'r').Append("\"/>");
						}
						AppendEnd(xml, field.Name);
						break;
				}
			}
			if (multilingual != null)
			{
				foreach (var alternatives in multilingual)
				{
					AppendStart(xml, alternatives.Key);
					foreach (var alternative in alternatives.Value)
						xml.Append(alternative.Xml);
					AppendEnd(xml, alternatives.Key);
				}
			}
			xml.Append("</rt>");
			return XmlByteConversionService.GetBytes(xml.ToString());
		}

		private static void AppendStart(StringBuilder xml, string name)
		{
			if (name.StartsWith(StoredField.CustomPrefix, StringComparison.Ordinal))
			{
				xml.Append("<Custom name=\"")
					.Append(SecurityElement.Escape(name.Substring(StoredField.CustomPrefix.Length))).Append("\">");
			}
			else
				xml.Append('<').Append(name).Append('>');
		}

		private static void AppendEnd(StringBuilder xml, string name)
		{
			xml.Append("</").Append(name.StartsWith(StoredField.CustomPrefix, StringComparison.Ordinal) ? Custom : name)
				.Append('>');
		}

		private StoredFieldKind GetKind(string className, string fieldName, Guid id)
		{
			var key = Tuple.Create(className, fieldName);
			if (m_kinds.TryGetValue(key, out var kind))
				return kind;
			// Guessing would store a list of objects in a way that can't be merged, or lose it.
			if (!m_mdc.FieldExists(className, fieldName, true))
				throw new InvalidDataException($"The {className} {id} has a field {fieldName}, which isn't in the model.");
			kind = GetKind((CellarPropertyType) m_mdc.GetFieldType(m_mdc.GetFieldId(className, fieldName, true)));
			m_kinds.Add(key, kind);
			return kind;
		}

		private static StoredFieldKind GetKind(CellarPropertyType type)
		{
			switch (type)
			{
				case CellarPropertyType.MultiString:
				case CellarPropertyType.MultiUnicode:
					return StoredFieldKind.MultiAlt;
				case CellarPropertyType.OwningAtomic:
					return StoredFieldKind.OwningAtomic;
				case CellarPropertyType.OwningSequence:
					return StoredFieldKind.OwningSequence;
				case CellarPropertyType.OwningCollection:
					return StoredFieldKind.OwningCollection;
				case CellarPropertyType.ReferenceAtomic:
					return StoredFieldKind.ReferenceAtomic;
				case CellarPropertyType.ReferenceSequence:
					return StoredFieldKind.ReferenceSequence;
				case CellarPropertyType.ReferenceCollection:
					return StoredFieldKind.ReferenceCollection;
				default:
					return StoredFieldKind.Value;
			}
		}

		/// <summary>
		/// The same data can come from a file, which is indented and has sorted attributes, or from an object. Make them
		/// equal, so a store only sees real changes.
		/// </summary>
		private static void Normalize(XElement element)
		{
			if (element.HasElements)
			{
				foreach (var space in element.Nodes().OfType<XText>().Where(text => string.IsNullOrWhiteSpace(text.Value)).ToList())
					space.Remove();
				foreach (var child in element.Elements())
					Normalize(child);
			}
			if (element.Attributes().Skip(1).Any())
			{
				element.ReplaceAttributes(element.Attributes()
					.OrderBy(attribute => attribute.Name.ToString(), StringComparer.Ordinal).ToArray());
			}
		}

		private static string ToString(XElement element)
		{
			var xml = new StringBuilder();
			using (var writer = XmlWriter.Create(xml, s_writerSettings))
				element.WriteTo(writer);
			return xml.ToString();
		}
	}
}
