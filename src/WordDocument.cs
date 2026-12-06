using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace ThirdPerson
{
    internal sealed class WordDocument
    {
        private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private const string DocumentPart = "word/document.xml";
        private readonly string path;
        private readonly XmlDocument document;
        private readonly List<TextLocation> locations = new List<TextLocation>();

        private sealed class TextLocation
        {
            public XmlNode Element;
            public int Offset;
        }

        private sealed class TextSegment
        {
            public XmlNode Element;
            public int Offset;
            public int Length;
        }

        public string Text { get; private set; }
        public string FilePath { get { return path; } }

        private WordDocument(string path, XmlDocument document)
        {
            this.path = path;
            this.document = document;
            Text = ReadText();
        }

        public static WordDocument Open(string path)
        {
            if (!string.Equals(Path.GetExtension(path), ".docx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Поддерживаются документы DOCX. Формат DOC не поддерживается.");

            XmlDocument document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (ZipArchive package = new ZipArchive(file, ZipArchiveMode.Read))
            {
                ZipArchiveEntry part = package.GetEntry(DocumentPart);
                if (part == null) throw new InvalidDataException("В DOCX не найден основной текст документа.");
                if (part.Length > 128L * 1024 * 1024) throw new InvalidDataException("Размер текста документа превышает допустимый предел.");
                long packageLength = 0;
                foreach (ZipArchiveEntry entry in package.Entries) {
                    if (entry.Length > 512L * 1024 * 1024 - packageLength)
                        throw new InvalidDataException("Общий размер содержимого DOCX превышает допустимый предел.");
                    packageLength += entry.Length;
                }
                XmlReaderSettings settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64000000 };
                using (Stream stream = part.Open())
                using (XmlReader reader = XmlReader.Create(stream, settings))
                    document.Load(reader);
            }
            return new WordDocument(Path.GetFullPath(path), document);
        }

        private string ReadText()
        {
            XmlNamespaceManager namespaces = new XmlNamespaceManager(document.NameTable);
            namespaces.AddNamespace("w", WordNamespace);
            XmlNodeList paragraphs = document.GetElementsByTagName("p", WordNamespace);
            StringBuilder text = new StringBuilder();
            for (int p = 0; p < paragraphs.Count; p++)
            {
                XmlNode paragraph = paragraphs[p];
                if (p > 0) AppendBreak(text, "\r\n");
                XmlNodeList content = paragraph.SelectNodes(".//w:t | .//w:tab | .//w:br | .//w:cr", namespaces);
                foreach (XmlNode node in content)
                {
                    if (NearestParagraph(node) != paragraph) continue;
                    if (node.LocalName == "t")
                    {
                        string value = node.InnerText;
                        for (int i = 0; i < value.Length; i++)
                        {
                            text.Append(value[i]);
                            locations.Add(new TextLocation { Element = node, Offset = i });
                        }
                    }
                    else if (node.LocalName == "tab") AppendBreak(text, "\t");
                    else AppendBreak(text, "\r\n");
                }
            }
            return text.ToString();
        }

        private static XmlNode NearestParagraph(XmlNode node)
        {
            for (XmlNode parent = node.ParentNode; parent != null; parent = parent.ParentNode)
                if (parent.LocalName == "p" && parent.NamespaceURI == WordNamespace) return parent;
            return null;
        }

        private void AppendBreak(StringBuilder text, string value)
        {
            foreach (char c in value)
            {
                text.Append(c);
                locations.Add(new TextLocation());
            }
        }

        public void Save(string outputPath, string sourceText, Conversion result)
        {
            Save(outputPath, sourceText, result, false);
        }

        public void Save(string outputPath, string sourceText, Conversion result, bool tracked)
        {
            if (sourceText != Text) throw new InvalidOperationException("Исходный текст изменён относительно открытого документа Word.");
            if (result.ChangeCount != result.Changes.Count)
                throw new InvalidOperationException("Слишком много замен для сохранения DOCX. Сохраните результат в TXT.");

            WordDocument working = new WordDocument(path, (XmlDocument)document.CloneNode(true));
            List<Mark> changes = new List<Mark>(result.Changes);
            changes.Sort(delegate(Mark left, Mark right) { return right.SourceStart.CompareTo(left.SourceStart); });
            int previousStart = Text.Length + 1;
            foreach (Mark change in changes)
            {
                if (change.Before == null || change.After == null || change.SourceStart < 0 ||
                    change.SourceLength <= 0 ||
                    change.SourceLength != change.Before.Length || change.SourceStart > Text.Length ||
                    change.SourceLength > Text.Length - change.SourceStart ||
                    string.CompareOrdinal(Text, change.SourceStart, change.Before, 0, change.SourceLength) != 0)
                    throw new InvalidOperationException("Не удалось сопоставить замену с исходным документом Word.");
                if (change.SourceStart + change.SourceLength > previousStart)
                    throw new InvalidOperationException("Замены пересекаются и не могут быть применены к документу Word.");
                previousStart = change.SourceStart;
                TextLocation first = working.locations[change.SourceStart];
                if (first.Element == null) throw new InvalidOperationException("Замена пересекает границу абзаца или иной элемент Word.");
                List<TextSegment> segments = new List<TextSegment>();
                for (int i = change.SourceStart; i < change.SourceStart + change.SourceLength; i++)
                {
                    TextLocation location = working.locations[i];
                    if (location.Element == null) throw new InvalidOperationException("Замена пересекает непечатный элемент Word.");
                    if (segments.Count > 0) {
                        TextSegment previous = segments[segments.Count - 1];
                        if (previous.Element == location.Element && previous.Offset + previous.Length == location.Offset) {
                            previous.Length++;
                            continue;
                        }
                    }
                    segments.Add(new TextSegment { Element = location.Element, Offset = location.Offset, Length = 1 });
                }

                if (tracked)
                {
                    int trackedSourceEnd = 0, trackedOutputStart = 0;
                    for (int i = 0; i < segments.Count; i++)
                    {
                        TextSegment segment = segments[i];
                        trackedSourceEnd += segment.Length;
                        int outputEnd = i == segments.Count - 1 ? change.After.Length :
                            (int)Math.Floor((double)trackedSourceEnd * change.After.Length / change.SourceLength);
                        AddTrackedChange(working.document, segment, change.After.Substring(trackedOutputStart, outputEnd - trackedOutputStart), change.SourceStart + i + 1);
                        trackedOutputStart = outputEnd;
                    }
                    continue;
                }

                for (int i = change.SourceStart + change.SourceLength - 1; i >= change.SourceStart; i--)
                {
                    TextLocation location = working.locations[i];
                    location.Element.InnerText = location.Element.InnerText.Remove(location.Offset, 1);
                }
                int sourceEnd = 0, outputStart = 0;
                for (int i = 0; i < segments.Count; i++)
                {
                    TextSegment segment = segments[i];
                    sourceEnd += segment.Length;
                    int outputEnd = i == segments.Count - 1 ? change.After.Length :
                        (int)Math.Floor((double)sourceEnd * change.After.Length / change.SourceLength);
                    if (outputEnd > outputStart)
                        segment.Element.InnerText = segment.Element.InnerText.Insert(segment.Offset, change.After.Substring(outputStart, outputEnd - outputStart));
                    outputStart = outputEnd;
                }
            }

            working.WritePackage(outputPath);
        }

        private static void AddTrackedChange(XmlDocument xml, TextSegment segment, string replacement, int id)
        {
            XmlNode textNode = segment.Element;
            XmlNode run = textNode.ParentNode;
            if (run == null || run.LocalName != "r" || run.NamespaceURI != WordNamespace)
                throw new InvalidOperationException("Не удалось записать исправление в структуру Word.");
            string value = textNode.InnerText;
            string before = value.Substring(0, segment.Offset);
            string deleted = value.Substring(segment.Offset, segment.Length);
            string after = value.Substring(segment.Offset + segment.Length);
            XmlNode parent = run.ParentNode;
            XmlNode next = run.NextSibling;
            XmlElement trailingRun = xml.CreateElement("w", "r", WordNamespace);
            XmlNode properties = run.SelectSingleNode("w:rPr", NamespaceManager(xml));
            if (properties != null) trailingRun.AppendChild(properties.CloneNode(true));
            if (after.Length > 0)
            {
                XmlElement trailingText = xml.CreateElement("w", "t", WordNamespace);
                trailingText.SetAttribute("space", "http://www.w3.org/XML/1998/namespace", "preserve");
                trailingText.InnerText = after;
                trailingRun.AppendChild(trailingText);
            }
            while (textNode.NextSibling != null) trailingRun.AppendChild(textNode.NextSibling);
            textNode.InnerText = before;
            XmlElement deletion = xml.CreateElement("w", "del", WordNamespace);
            deletion.SetAttribute("id", WordNamespace, id.ToString());
            deletion.SetAttribute("author", WordNamespace, "Третье лицо");
            deletion.SetAttribute("date", WordNamespace, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
            deletion.AppendChild(MakeRun(xml, run, "delText", deleted));
            parent.InsertBefore(deletion, next);
            if (replacement.Length > 0)
            {
                XmlElement insertion = xml.CreateElement("w", "ins", WordNamespace);
                insertion.SetAttribute("id", WordNamespace, (id + 10000000).ToString());
                insertion.SetAttribute("author", WordNamespace, "Третье лицо");
                insertion.SetAttribute("date", WordNamespace, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
                insertion.AppendChild(MakeRun(xml, run, "t", replacement));
                parent.InsertBefore(insertion, next);
            }
            if (trailingRun.ChildNodes.Count > (properties == null ? 0 : 1)) parent.InsertBefore(trailingRun, next);
        }

        private static XmlElement MakeRun(XmlDocument xml, XmlNode originalRun, string textName, string value)
        {
            XmlElement run = xml.CreateElement("w", "r", WordNamespace);
            XmlNode properties = originalRun.SelectSingleNode("w:rPr", NamespaceManager(xml));
            if (properties != null) run.AppendChild(properties.CloneNode(true));
            XmlElement text = xml.CreateElement("w", textName, WordNamespace);
            text.SetAttribute("space", "http://www.w3.org/XML/1998/namespace", "preserve");
            text.InnerText = value;
            run.AppendChild(text);
            return run;
        }

        private static XmlNamespaceManager NamespaceManager(XmlDocument xml)
        {
            XmlNamespaceManager manager = new XmlNamespaceManager(xml.NameTable);
            manager.AddNamespace("w", WordNamespace);
            return manager;
        }

        private void WritePackage(string outputPath)
        {
            string fullPath = Path.GetFullPath(outputPath);
            string directory = Path.GetDirectoryName(fullPath);
            string temporaryPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (FileStream targetFile = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (ZipArchive target = new ZipArchive(targetFile, ZipArchiveMode.Create))
                using (FileStream sourceFile = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (ZipArchive source = new ZipArchive(sourceFile, ZipArchiveMode.Read))
                {
                    foreach (ZipArchiveEntry entry in source.Entries)
                    {
                        ZipArchiveEntry copy = target.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                        copy.LastWriteTime = entry.LastWriteTime;
                        copy.ExternalAttributes = entry.ExternalAttributes;
                        using (Stream input = entry.Open())
                        using (Stream output = copy.Open())
                        {
                            if (entry.FullName == DocumentPart)
                            {
                                XmlWriterSettings settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false, CloseOutput = false };
                                using (XmlWriter writer = XmlWriter.Create(output, settings)) document.Save(writer);
                            }
                            else input.CopyTo(output);
                        }
                    }
                }
                if (File.Exists(fullPath)) File.Replace(temporaryPath, fullPath, null);
                else File.Move(temporaryPath, fullPath);
            }
            catch
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                throw;
            }
        }
    }
}
