using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;

namespace AlcoBarrier
{
    /// <summary>
    /// Разбор XML-ответов Innerage.
    /// ДОБАВЛЕНО (рефакторинг XmlHandler): класс без состояния — каждый вызов работает
    /// со своим XmlDocument, поэтому его безопасно вызывать из фоновых потоков.
    ///
    /// Безопасность: DTD запрещены, внешние сущности не разрешаются, размер документа
    /// ограничен. Раньше XmlDocument.LoadXml позволял XXE (чтение file:///…)
    /// и раскрытие entity-бомб.
    /// </summary>
    internal static class InnerageXmlParser
    {
        private const long MaxDocumentCharacters = 20L * 1024 * 1024;

        private static readonly XmlReaderSettings SafeSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocumentCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
            CheckCharacters = true,
            CloseInput = true
        };

        /// <summary>
        /// Текст первого элемента с указанным локальным именем (без namespace-префикса).
        /// Возвращает пустую строку, если ответ не разобран или узел не найден.
        /// </summary>
        public static string GetElementText(string xml, string elementName)
        {
            if (string.IsNullOrWhiteSpace(elementName))
                return string.Empty;

            if (!TryLoad(xml, out XmlDocument document, out string error))
            {
                Logger.Warning($"Innerage XML ({elementName}): {error}");
                return string.Empty;
            }

            XmlElement element = FindFirstElement(document, elementName);
            if (element == null)
                return string.Empty;

            // Склеиваем текст вложенных элементов через пробел (как раньше, но без
            // хвостового пробела и с обрезкой). Если вложенных элементов нет —
            // отдаём собственный текст узла.
            var parts = new List<string>();
            foreach (XmlNode child in element.ChildNodes)
            {
                if (child is XmlElement childElement)
                {
                    string text = childElement.InnerText.Trim();
                    if (text.Length > 0)
                        parts.Add(text);
                }
            }

            if (parts.Count == 0)
                return element.InnerText.Trim();

            return string.Join(" ", parts);
        }

        /// <summary>
        /// URL следующей страницы из ответа Innerage (PagedQueryResult/NextPageUrl).
        /// Возвращает null, если ответ не разобран или страниц больше нет.
        /// ДОБАВЛЕНО: ответ Innerage постраничный (по умолчанию 25 пользователей),
        /// без перехода по NextPageUrl синхронизация видела только первую страницу.
        /// </summary>
        public static string GetNextPageUrl(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml))
                return null;

            if (!TryLoad(xml, out XmlDocument document, out _))
                return null;

            XmlElement next = FindFirstElement(document, "NextPageUrl");
            if (next == null)
                return null;

            string url = next.InnerText.Trim();
            return url.Length == 0 ? null : url;
        }

        /// <summary>
        /// Готовит XML для AddOrUpdate: все карты пользователя в минимальном формате,
        /// у указанной карты меняется State. Полный XML объекта Integriti принимать
        /// отказывается (500), а один &lt;Card&gt; заменяет весь набор карт и удаляет
        /// остальные — поэтому отправляем все карты сразу.
        /// Вход — ответ на GET /User/User?FullObject=True&amp;Address=… (PagedQueryResult).
        /// </summary>
        public static bool TryBuildCardStateUpdate(
            string responseXml,
            string cardData,
            bool block,
            string fallbackCardTemplate,
            out string updatedUserXml,
            out string error)
        {
            updatedUserXml = null;
            error = null;

            if (string.IsNullOrWhiteSpace(responseXml))
            {
                error = "пустой ответ Innerage";
                return false;
            }

            if (string.IsNullOrWhiteSpace(cardData))
            {
                error = "не задан CardData карты";
                return false;
            }

            if (!TryLoad(responseXml, out XmlDocument document, out string loadError))
            {
                error = loadError;
                return false;
            }

            XmlElement user = FindFirstElement(document, "User");
            if (user == null)
            {
                error = "в ответе нет элемента User";
                return false;
            }

            string address = GetChildText(user, "Address");
            if (string.IsNullOrEmpty(address))
                address = user.GetAttribute("Address");

            if (string.IsNullOrEmpty(address))
            {
                error = "у пользователя нет Address";
                return false;
            }

            XmlElement target = null;
            foreach (XmlNode node in user.GetElementsByTagName("Card"))
            {
                if (!(node is XmlElement card))
                    continue;

                string data = GetChildText(card, "CardData");
                string number = GetChildText(card, "CardNumber");

                if (string.Equals(data, cardData, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(number, cardData, StringComparison.OrdinalIgnoreCase))
                {
                    target = card;
                    break;
                }
            }

            if (target == null)
            {
                error = $"карта {cardData} не найдена у пользователя";
                return false;
            }

            var output = new XmlDocument();
            XmlElement root = output.CreateElement("User");
            root.SetAttribute("Address", address);
            XmlElement cardsElement = output.CreateElement("Cards");
            root.AppendChild(cardsElement);

            foreach (XmlNode node in user.GetElementsByTagName("Card"))
            {
                if (!(node is XmlElement card))
                    continue;

                XmlElement newCard = output.CreateElement("Card");
                bool isTarget = ReferenceEquals(card, target);

                // Для НЕцелевых карт передаём ID/RowVersion: Integriti обновит их
                // на месте и не тронет State. Для целевой карты ID передавать нельзя:
                // с ним сервер отвечает 200, но State игнорирует.
                if (!isTarget)
                {
                    string otherId = GetChildText(card, "ID");
                    if (string.IsNullOrEmpty(otherId))
                        otherId = card.GetAttribute("ID");

                    string otherRowVersion = GetChildText(card, "RowVersion");
                    if (!string.IsNullOrEmpty(otherId))
                    {
                        newCard.SetAttribute("ID", otherId);
                        AddTextElement(output, newCard, "ID", otherId);
                    }

                    if (!string.IsNullOrEmpty(otherRowVersion))
                        AddTextElement(output, newCard, "RowVersion", otherRowVersion);
                }

                AddTextElement(output, newCard, "Name", GetChildText(card, "Name"));
                AddTextElement(output, newCard, "Notes", GetChildText(card, "Notes"));

                XmlElement siteRef = FindChildRef(card, "Site");
                if (siteRef != null)
                {
                    XmlElement site = output.CreateElement("Site");
                    XmlElement siteRefCopy = output.CreateElement("Ref");
                    CopyAttributes(siteRef, siteRefCopy);
                    site.AppendChild(siteRefCopy);
                    newCard.AppendChild(site);
                }

                AddTextElement(output, newCard, "State",
                    isTarget ? (block ? "Unused" : "Active") : GetChildText(card, "State"));

                AddTextElement(output, newCard, "StartDateTime", GetChildText(card, "StartDateTime"));
                AddTextElement(output, newCard, "ExpiryDateTime", GetChildText(card, "ExpiryDateTime"));

                XmlElement cardType = output.CreateElement("CardType");
                XmlElement cardRef = output.CreateElement("Ref");
                cardRef.SetAttribute("Type", "CardTemplate");

                XmlElement sourceRef = FindChildRef(card, "CardType");
                string templateId = sourceRef?.GetAttribute("ID") ?? string.Empty;
                if (string.IsNullOrEmpty(templateId) && isTarget)
                    templateId = (fallbackCardTemplate ?? string.Empty).Trim();

                if (string.IsNullOrEmpty(templateId))
                {
                    string dataForError = GetChildText(card, "CardData");
                    error = $"у карты {dataForError} не задан CardTemplate";
                    return false;
                }

                cardRef.SetAttribute("PartitionID", sourceRef?.GetAttribute("PartitionID") ?? "0");
                cardRef.SetAttribute("ID", templateId);
                cardType.AppendChild(cardRef);
                newCard.AppendChild(cardType);

                string data = GetChildText(card, "CardData");
                string number = GetChildText(card, "CardNumber");
                AddTextElement(output, newCard, "CardSerialNumber", GetChildText(card, "CardSerialNumber"));
                AddTextElement(output, newCard, "CardNumber", string.IsNullOrEmpty(number) ? data : number);
                AddTextElement(output, newCard, "CardNumberNumeric", GetChildText(card, "CardNumberNumeric"));
                AddTextElement(output, newCard, "IssueNumber", GetChildText(card, "IssueNumber"));
                AddTextElement(output, newCard, "CardData", data);

                XmlElement external = FindChildElement(card, "ExternalCredentials");
                newCard.AppendChild(external != null
                    ? output.ImportNode(external, true)
                    : output.CreateElement("ExternalCredentials"));

                AddTextElement(output, newCard, "CloudCredentialType",
                    GetChildText(card, "CloudCredentialType") is string cloud && cloud.Length > 0
                        ? cloud
                        : "None");

                cardsElement.AppendChild(newCard);
            }

            updatedUserXml = root.OuterXml;
            return true;
        }

        private static XmlElement FindChildElement(XmlElement parent, string localName)
        {
            foreach (XmlNode child in parent.ChildNodes)
            {
                if (child is XmlElement element &&
                    string.Equals(element.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                {
                    return element;
                }
            }

            return null;
        }

        private static XmlElement FindChildRef(XmlElement parent, string parentLocalName)
        {
            XmlElement container = FindChildElement(parent, parentLocalName);
            return container == null ? null : FindChildElement(container, "Ref");
        }

        private static void CopyAttributes(XmlElement source, XmlElement target)
        {
            foreach (XmlAttribute attribute in source.Attributes)
                target.SetAttribute(attribute.Name, attribute.Value);
        }

        private static void AddTextElement(XmlDocument document, XmlElement parent, string name, string value)
        {
            XmlElement element = document.CreateElement(name);
            element.InnerText = value ?? string.Empty;
            parent.AppendChild(element);
        }

        /// <summary>
        /// Снимок критичных полей карты для пост-проверки после AddOrUpdate.
        /// ID/RowVersion/CreationDate/ModifiedDate/LastUsed и State не входят:
        /// Integriti пересоздаёт карту, а State меняется намеренно.
        /// </summary>
        public static bool TryGetCardSnapshot(
            string responseXml,
            string cardData,
            out string state,
            out string signature,
            out int cardCount,
            out string error)
        {
            state = null;
            signature = null;
            cardCount = 0;
            error = null;

            if (string.IsNullOrWhiteSpace(responseXml))
            {
                error = "пустой ответ Innerage";
                return false;
            }

            if (!TryLoad(responseXml, out XmlDocument document, out string loadError))
            {
                error = loadError;
                return false;
            }

            XmlElement user = FindFirstElement(document, "User");
            if (user == null)
            {
                error = "в ответе нет элемента User";
                return false;
            }

            XmlElement target = null;
            foreach (XmlNode node in user.GetElementsByTagName("Card"))
            {
                if (!(node is XmlElement card))
                    continue;

                cardCount++;

                if (target != null)
                    continue;

                string data = GetChildText(card, "CardData");
                string number = GetChildText(card, "CardNumber");
                if (string.Equals(data, cardData, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(number, cardData, StringComparison.OrdinalIgnoreCase))
                {
                    target = card;
                }
            }

            if (target == null)
            {
                error = $"карта {cardData} не найдена у пользователя";
                return false;
            }

            state = GetChildText(target, "State");
            signature = BuildCardSignature(target);
            return true;
        }

        /// <summary>
        /// Подпись состояний всех карт пользователя, кроме указанной.
        /// Нужна, чтобы обнаружить побочную разблокировку остальных карт.
        /// </summary>
        public static string GetOtherCardsStateSignature(string responseXml, string targetCardData)
        {
            if (string.IsNullOrWhiteSpace(responseXml))
                return null;

            if (!TryLoad(responseXml, out XmlDocument document, out _))
                return null;

            XmlElement user = FindFirstElement(document, "User");
            if (user == null)
                return null;

            var parts = new List<string>();
            foreach (XmlNode node in user.GetElementsByTagName("Card"))
            {
                if (!(node is XmlElement card))
                    continue;

                string data = GetChildText(card, "CardData");
                string number = GetChildText(card, "CardNumber");
                bool isTarget = string.Equals(data, targetCardData, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(number, targetCardData, StringComparison.OrdinalIgnoreCase);
                if (isTarget)
                    continue;

                parts.Add(data + "=" + GetChildText(card, "State"));
            }

            parts.Sort(StringComparer.Ordinal);
            return string.Join("|", parts);
        }

        private static string BuildCardSignature(XmlElement card)
        {
            var parts = new List<string>
            {
                "Name=" + GetChildText(card, "Name"),
                "Notes=" + GetChildText(card, "Notes"),
                "Start=" + GetChildText(card, "StartDateTime"),
                "Expiry=" + GetChildText(card, "ExpiryDateTime"),
                "Serial=" + GetChildText(card, "CardSerialNumber"),
                "Number=" + GetChildText(card, "CardNumber"),
                "Numeric=" + GetChildText(card, "CardNumberNumeric"),
                "Issue=" + GetChildText(card, "IssueNumber"),
                "Data=" + GetChildText(card, "CardData")
            };

            XmlElement cardRef = FindChildRef(card, "CardType");
            parts.Add("CardType=" + (cardRef == null
                ? string.Empty
                : cardRef.GetAttribute("PartitionID") + "/" + cardRef.GetAttribute("ID")));

            XmlElement siteRef = FindChildRef(card, "Site");
            parts.Add("Site=" + (siteRef == null
                ? string.Empty
                : siteRef.GetAttribute("PartitionID") + "/" + siteRef.GetAttribute("ID")));

            XmlElement external = FindChildElement(card, "ExternalCredentials");
            parts.Add("External=" + (external == null || external.ChildNodes.Count == 0
                ? string.Empty
                : external.OuterXml));

            return string.Join("|", parts);
        }

        /// <summary>
        /// Разбирает ответ Innerage в список карт: одна запись на карту.
        /// Пользователи без карт пропускаются, значения обрезаются, комментарии
        /// и служебные узлы игнорируются.
        /// </summary>
        public static UsersParseResult ParseUserCards(string xml)
        {
            var result = new UsersParseResult();

            if (!TryLoad(xml, out XmlDocument document, out string error))
            {
                result.Error = error;
                return result;
            }

            result.XmlParsed = true;

            XmlElement rows = FindFirstElement(document, "Rows");
            if (rows == null)
            {
                result.Warning = "в ответе нет элемента Rows";
                return result;
            }

            result.StructureFound = true;

            var cards = new List<EmployeeCard>();
            var seenCardNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int usersSeen = 0;
            int cardsWithoutNumber = 0;
            int duplicateCards = 0;

            foreach (XmlNode userNode in rows.ChildNodes)
            {
                if (!(userNode is XmlElement user))
                    continue;

                usersSeen++;

                string userName = GetChildText(user, "Name");
                string userAddress = GetChildText(user, "Address");

                foreach (XmlElement cardElement in FindDescendants(user, "Card"))
                {
                    string cardNumber = GetChildText(cardElement, "Name");
                    if (cardNumber.Length == 0)
                    {
                        cardsWithoutNumber++;
                        continue;
                    }

                    if (!seenCardNumbers.Add(cardNumber))
                    {
                        duplicateCards++;
                        continue;
                    }

                    cards.Add(new EmployeeCard
                    {
                        UserName = userName,
                        UserAddress = userAddress,
                        CardNumber = cardNumber,
                        CardData = GetChildText(cardElement, "CardData"),
                        CardId = GetChildText(cardElement, "ID"),
                        CardTemplate = GetCardTemplate(cardElement)
                    });
                }
            }

            result.Cards = cards;
            result.UsersSeen = usersSeen;

            if (cards.Count == 0)
            {
                result.Warning = "Rows найден, но карт не найдено";
            }
            else
            {
                var notes = new List<string>();
                if (cardsWithoutNumber > 0)
                    notes.Add($"карт без номера: {cardsWithoutNumber}");
                if (duplicateCards > 0)
                    notes.Add($"дублей номера карты: {duplicateCards}");

                if (notes.Count > 0)
                    result.Warning = string.Join(", ", notes) + $"; пользователей в ответе: {usersSeen}";
            }

            return result;
        }

        private static string GetCardTemplate(XmlElement cardElement)
        {
            // Ref ищется на любой глубине внутри Card: и <CardType><Ref/></CardType>,
            // и <Ref/> прямо в Card.
            foreach (XmlElement refElement in FindDescendants(cardElement, "Ref"))
            {
                string type = GetAttribute(refElement, "Type");
                if (!string.Equals(type, "CardTemplate", StringComparison.OrdinalIgnoreCase))
                    continue;

                string id = GetAttribute(refElement, "ID");
                if (id.Length > 0)
                    return id;
            }

            return string.Empty;
        }

        private static string GetChildText(XmlElement parent, string localName)
        {
            foreach (XmlNode child in parent.ChildNodes)
            {
                if (child is XmlElement element && NameEquals(element, localName))
                    return element.InnerText.Trim();
            }

            return string.Empty;
        }

        private static string GetAttribute(XmlElement element, string localName)
        {
            if (element.Attributes == null)
                return string.Empty;

            foreach (XmlAttribute attribute in element.Attributes)
            {
                if (string.Equals(attribute.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                    return (attribute.Value ?? string.Empty).Trim();
            }

            return string.Empty;
        }

        private static IEnumerable<XmlElement> FindDescendants(XmlElement root, string localName)
        {
            foreach (XmlNode node in root.GetElementsByTagName("*"))
            {
                if (node is XmlElement element && NameEquals(element, localName))
                    yield return element;
            }
        }

        private static XmlElement FindFirstElement(XmlDocument document, string localName)
        {
            foreach (XmlNode node in document.GetElementsByTagName("*"))
            {
                if (node is XmlElement element && NameEquals(element, localName))
                    return element;
            }

            return null;
        }

        private static bool NameEquals(XmlElement element, string localName)
        {
            return string.Equals(element.LocalName, localName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryLoad(string xml, out XmlDocument document, out string error)
        {
            document = null;
            error = null;

            if (string.IsNullOrWhiteSpace(xml))
            {
                error = "пустой ответ";
                return false;
            }

            try
            {
                using (var stringReader = new StringReader(xml))
                using (var reader = XmlReader.Create(stringReader, SafeSettings))
                {
                    var loaded = new XmlDocument { XmlResolver = null, PreserveWhitespace = false };
                    loaded.Load(reader);
                    document = loaded;
                    return true;
                }
            }
            catch (XmlException ex)
            {
                error = "некорректный XML: " + ex.Message;
                return false;
            }
        }
    }
}
