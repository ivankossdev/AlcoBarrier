using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using AlcoBarrier;

/// <summary>
/// Харнесс для проверки парсера Innerage. Компилируется скриптом
/// tests/run-xml-parser-tests.ps1 и запускается из временного каталога.
/// Возвращает 0, если все проверки прошли, иначе количество проваленных.
/// </summary>
internal static class XmlParserHarness
{
    private static int _failed;
    private static MethodInfo _parseCards;
    private static MethodInfo _elementText;
    private static MethodInfo _getNextPageUrl;
    private static MethodInfo _buildCardUpdate;
    private static MethodInfo _cardSnapshot;
    private static MethodInfo _isZeroMeasurement;
    private static MethodInfo _isPositiveMeasurement;

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        Assembly assembly = typeof(UsersParseResult).Assembly;
        Type parser = assembly.GetType("AlcoBarrier.InnerageXmlParser", true);
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        _parseCards = parser.GetMethod("ParseUserCards", flags);
        _elementText = parser.GetMethod("GetElementText", flags);
        _getNextPageUrl = parser.GetMethod("GetNextPageUrl", flags);
        _buildCardUpdate = parser.GetMethod("TryBuildCardStateUpdate", flags);
        _cardSnapshot = parser.GetMethod("TryGetCardSnapshot", flags);

        Type measurementProcessor = assembly.GetType("AlcoBarrier.MeasurementProcessor", true);
        _isZeroMeasurement = measurementProcessor.GetMethod("IsZeroMeasurement", flags);
        _isPositiveMeasurement = measurementProcessor.GetMethod("IsPositiveMeasurement", flags);

        if (_parseCards == null || _elementText == null || _getNextPageUrl == null ||
            _buildCardUpdate == null || _cardSnapshot == null || _isZeroMeasurement == null ||
            _isPositiveMeasurement == null)
        {
            Console.WriteLine("Не найдены методы InnerageXmlParser — харнесс не соответствует сборке.");
            return 99;
        }

        CardsTests();
        PaginationTests();
        CardUpdateTests();
        AlcoPollingTests();
        ElementTextTests();
        MeasurementTests();
        DeviceEventTests();
        AmbiguityTests();
        AlcoClockTests();
        WatchdogServiceTests();
        AlcoMemoryTests();
        LogUserIdempotencyTests();
        EventsIdempotencyTests();
        AuditTests();
        BasicAuthTests();
        AlcoDevicesTests();
        SettingsTests();
        LogRetentionTests();
        LogRotationTests();

        Console.WriteLine();
        if (_failed == 0)
        {
            Console.WriteLine("Все проверки пройдены.");
            return 0;
        }

        Console.WriteLine("Провалено проверок: " + _failed);
        return 1;
    }

    private static void CardsTests()
    {
        const string twoCards =
            "<Users><Rows><User><Name>Иван</Name><Address>U1</Address><Cards>" +
            "<Card><Name>1111</Name><ID>id1</ID><CardData>D1</CardData>" +
            "<CardType><Ref Type=\"CardTemplate\" ID=\"tpl1\" /></CardType></Card>" +
            "<Card><Name>2222</Name></Card></Cards></User></Rows></Users>";

        UsersParseResult two = Parse(twoCards);
        Check("1. две карты дают две записи", two.Cards.Count == 2, Describe(two));
        Check("1a. поля первой карты корректны",
            two.Cards.Count > 0 &&
            two.Cards[0].UserName == "Иван" && two.Cards[0].UserAddress == "U1" &&
            two.Cards[0].CardNumber == "1111" && two.Cards[0].CardId == "id1" &&
            two.Cards[0].CardData == "D1" && two.Cards[0].CardTemplate == "tpl1",
            Describe(two));
        Check("1b. вторая карта не наследует поля первой",
            two.Cards.Count > 1 &&
            two.Cards[1].CardNumber == "2222" && two.Cards[1].CardId == "" &&
            two.Cards[1].CardData == "" && two.Cards[1].CardTemplate == "",
            Describe(two));

        const string withComment =
            "<Users><Rows><!-- служебный комментарий --><User><Name>A</Name><Address>U1</Address>" +
            "<Cards><Card><Name>1111</Name></Card></Cards></User></Rows></Users>";
        UsersParseResult commented = Parse(withComment);
        Check("2. комментарий внутри Rows не создаёт запись", commented.Cards.Count == 1, Describe(commented));

        const string withSpaces =
            "<Users><Rows><User><Name>  Иван </Name><Address>\n U1 \n</Address><Cards>" +
            "<Card><Name> 1111 </Name><ID> id1 </ID></Card></Cards></User></Rows></Users>";
        UsersParseResult spaces = Parse(withSpaces);
        Check("3. пробелы и переводы строк обрезаются",
            spaces.Cards.Count == 1 &&
            spaces.Cards[0].UserName == "Иван" && spaces.Cards[0].UserAddress == "U1" &&
            spaces.Cards[0].CardNumber == "1111" && spaces.Cards[0].CardId == "id1",
            Describe(spaces));

        const string prefixed =
            "<s:Users xmlns:s=\"urn:x\"><s:Rows><s:User><s:Name>A</s:Name><s:Address>U1</s:Address>" +
            "<s:Cards><s:Card><s:Name>1111</s:Name></s:Card></s:Cards></s:User></s:Rows></s:Users>";
        UsersParseResult prefixedResult = Parse(prefixed);
        Check("4. XML с namespace-префиксом разобран",
            prefixedResult.XmlParsed && prefixedResult.StructureFound &&
            prefixedResult.Cards.Count == 1 && prefixedResult.Cards[0].CardNumber == "1111",
            Describe(prefixedResult));

        const string defaultNamespace =
            "<Users xmlns=\"urn:x\"><Rows><User><Name>A</Name><Address>U1</Address>" +
            "<Cards><Card><Name>1111</Name></Card></Cards></User></Rows></Users>";
        UsersParseResult defaultNs = Parse(defaultNamespace);
        Check("5. XML с default namespace разобран",
            defaultNs.StructureFound && defaultNs.Cards.Count == 1, Describe(defaultNs));

        const string refInCard =
            "<Users><Rows><User><Name>A</Name><Address>U1</Address><Cards>" +
            "<Card><Name>1111</Name><Ref Type=\"CardTemplate\" ID=\"tpl1\" /></Card>" +
            "</Cards></User></Rows></Users>";
        UsersParseResult refResult = Parse(refInCard);
        Check("6. Ref прямо в Card даёт шаблон",
            refResult.Cards.Count == 1 && refResult.Cards[0].CardTemplate == "tpl1", Describe(refResult));

        UsersParseResult errorXml = Parse("<Error><Message>Access denied</Message></Error>");
        Check("7. чужой корректный XML: XmlParsed, но структуры нет",
            errorXml.XmlParsed && !errorXml.StructureFound && errorXml.Cards.Count == 0 &&
            !string.IsNullOrEmpty(errorXml.Warning),
            Describe(errorXml));

        UsersParseResult emptyRows = Parse("<Users><Rows /></Users>");
        Check("8. пустой Rows: структура есть, карт нет",
            emptyRows.XmlParsed && emptyRows.StructureFound && emptyRows.Cards.Count == 0 &&
            !string.IsNullOrEmpty(emptyRows.Warning),
            Describe(emptyRows));

        UsersParseResult withoutCards = Parse(
            "<Users><Rows><User><Name>A</Name><Address>U1</Address><Cards /></User></Rows></Users>");
        Check("9. пользователь без карт не даёт записи",
            withoutCards.StructureFound && withoutCards.Cards.Count == 0, Describe(withoutCards));

        const string duplicates =
            "<Users><Rows><User><Name>A</Name><Address>U1</Address><Cards><Card><Name>1111</Name></Card></Cards></User>" +
            "<User><Name>B</Name><Address>U2</Address><Cards><Card><Name>1111</Name></Card></Cards></User></Rows></Users>";
        UsersParseResult duplicatesResult = Parse(duplicates);
        Check("10. дубль номера карты: обе записи сохранены + предупреждение",
            duplicatesResult.Cards.Count == 2 && !string.IsNullOrEmpty(duplicatesResult.Warning) &&
            duplicatesResult.Warning.Contains("дубл") &&
            duplicatesResult.Warning.Contains("сохранены все"),
            Describe(duplicatesResult));

        const string xxe =
            "<!DOCTYPE r [<!ENTITY ext SYSTEM \"file:///C:/Windows/win.ini\">]>" +
            "<Users><Rows><User><Name>&ext;</Name></User></Rows></Users>";
        UsersParseResult xxeResult = Parse(xxe);
        Check("11. XXE отклонён", !xxeResult.XmlParsed, Describe(xxeResult));

        string bomb =
            "<!DOCTYPE lolz [<!ENTITY lol \"lol\">" +
            "<!ENTITY lol1 \"&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;\">" +
            "<!ENTITY lol2 \"&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;&lol1;\">" +
            "<!ENTITY lol3 \"&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;&lol2;\">" +
            "<!ENTITY lol4 \"&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;&lol3;\">]>" +
            "<Users><Rows><User><Name>&lol4;</Name><Address>U1</Address></User></Rows></Users>";
        UsersParseResult bombResult = Parse(bomb);
        Check("12. entity-бомба отклонена", !bombResult.XmlParsed, Describe(bombResult));

        foreach (string bad in new string[] { "", "   ", "Message :Connection refused", null })
        {
            UsersParseResult badResult = Parse(bad);
            string label = bad == null ? "null" : "\"" + bad + "\"";
            Check("13. невалидный ответ " + label + " => ошибка разбора",
                !badResult.XmlParsed && badResult.Cards.Count == 0, Describe(badResult));
        }
    }

    private static void PaginationTests()
    {
        const string paged =
            "<PagedQueryResult><TotalRecords>1262</TotalRecords><Page>1</Page><PageSize>1000</PageSize>" +
            "<NextPageUrl>http://host/restApi/v2/User/User?Page=2&amp;PageSize=1000&amp;FullObject=true&amp;</NextPageUrl>" +
            "</PagedQueryResult>";

        Check("1d. NextPageUrl извлекается и разэкранируется",
            NextPageUrl(paged) == "http://host/restApi/v2/User/User?Page=2&PageSize=1000&FullObject=true&",
            NextPageUrl(paged));

        Check("1e. без NextPageUrl возвращается null",
            NextPageUrl("<PagedQueryResult><TotalRecords>0</TotalRecords></PagedQueryResult>") == null);

        Check("1f. битый XML не даёт URL", NextPageUrl("<PagedQueryResult>") == null);
    }

    private static string NextPageUrl(string xml)
    {
        return (string)_getNextPageUrl.Invoke(null, new object[] { xml });
    }

    private static void CardUpdateTests()
    {
        const string userXml =
            "<PagedQueryResult><Rows><User PartitionID=\"0\" ID=\"U1\"><Address>U1</Address><Cards>" +
            "<Card ID=\"card-1\"><ID>card-1</ID><RowVersion>10</RowVersion>" +
            "<Name>1A0000000000000000159E04</Name><Notes>note-1</Notes>" +
            "<Site><Ref Type=\"SiteKeyword\" PartitionID=\"0\" ID=\"3\" Name=\"MNV\" /></Site>" +
            "<CardData>1A0000000000000000159E04</CardData>" +
            "<CardNumber>1A0000000000000000159E04</CardNumber><State>Active</State>" +
            "<StartDateTime>2026-01-01T00:00:00</StartDateTime>" +
            "<ExpiryDateTime>2027-01-01T00:00:00</ExpiryDateTime>" +
            "<CardType><Ref Type=\"CardTemplate\" PartitionID=\"0\" ID=\"TM60\" /></CardType>" +
            "<CardSerialNumber>SN1</CardSerialNumber>" +
            "<CardNumberNumeric>0</CardNumberNumeric><IssueNumber>0</IssueNumber></Card>" +
            "<Card ID=\"card-2\"><ID>card-2</ID><RowVersion>11</RowVersion>" +
            "<Name>1A00000000000000004F95D1</Name><Notes></Notes>" +
            "<CardData>1A00000000000000004F95D1</CardData>" +
            "<CardNumber>1A00000000000000004F95D1</CardNumber><State>Unused</State>" +
            "<CardType><Ref Type=\"CardTemplate\" PartitionID=\"0\" ID=\"TM60\" /></CardType></Card>" +
            "</Cards></User></Rows></PagedQueryResult>";

        const string target = "1A0000000000000000159E04";

        bool ok = BuildCardUpdate(userXml, target, true, null, out string updated, out string error);
        Check("1g. обновление собирает все карты пользователя", ok, error);

        XmlDocument document = Load(updated);
        Check("1h. обе карты сохранены", document.SelectNodes("//User/Cards/Card").Count == 2, updated);
        Check("1i. состояние целевой карты изменено",
            TextOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']/State") == "Unused",
            updated);
        Check("1j. вторая карта и её шаблон сохранены",
            TextOf(document, "//User/Cards/Card[CardData='1A00000000000000004F95D1']/State") == "Unused" &&
            AttributeOf(document, "//User/Cards/Card[CardData='1A00000000000000004F95D1']/CardType/Ref", "ID") == "TM60",
            updated);
        Check("1k. отсутствующая карта не обновляется",
            !BuildCardUpdate(userXml, "DEADBEEF", true, null, out _, out string missingError) &&
            !string.IsNullOrEmpty(missingError), missingError);

        Check("1l. ID и RowVersion карты не отправляются",
            AttributeOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']", "ID") == null &&
            TextOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']/ID") == null &&
            TextOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']/RowVersion") == null,
            updated);

        Check("1m. критичные поля карты сохранены",
            TextOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']/Notes") == "note-1" &&
            TextOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']/ExpiryDateTime") == "2027-01-01T00:00:00" &&
            TextOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']/CardSerialNumber") == "SN1" &&
            AttributeOf(document, "//User/Cards/Card[CardData='1A0000000000000000159E04']/Site/Ref", "ID") == "3",
            updated);

        GetCardSnapshot(userXml, target, out string stateBefore, out string signatureBefore,
            out int countBefore, out string snapshotErrorBefore);
        GetCardSnapshot(updated, target, out string stateAfter, out string signatureAfter,
            out int countAfter, out string snapshotErrorAfter);
        Check("1n. пост-проверка: состояние изменилось", stateAfter == "Unused",
            $"{stateBefore}->{stateAfter}, {snapshotErrorAfter}");
        Check("1o. пост-проверка: подпись полей не изменилась",
            signatureBefore == signatureAfter && countBefore == countAfter &&
            string.IsNullOrEmpty(snapshotErrorBefore) && string.IsNullOrEmpty(snapshotErrorAfter),
            $"before={signatureBefore}; after={signatureAfter}");

        const string noTemplateXml =
            "<PagedQueryResult><Rows><User Address=\"U1\"><Cards><Card>" +
            "<Name>X</Name><CardData>1A0000000000000000AAAA</CardData>" +
            "<CardNumber>1A0000000000000000AAAA</CardNumber><State>Active</State>" +
            "<CardType /></Card></Cards></User></Rows></PagedQueryResult>";

        bool withFallback = BuildCardUpdate(noTemplateXml, "1A0000000000000000AAAA", true, "TM60",
            out string fallbackXml, out string fallbackError);
        Check("1p. пустой CardType: используется шаблон из events",
            withFallback &&
            AttributeOf(Load(fallbackXml), "//User/Cards/Card/CardType/Ref", "ID") == "TM60",
            fallbackError);

        bool withoutFallback = BuildCardUpdate(noTemplateXml, "1A0000000000000000AAAA", true, null,
            out _, out string noTemplateError);
        Check("1q. пустой CardType без шаблона — ошибка",
            !withoutFallback && !string.IsNullOrEmpty(noTemplateError), noTemplateError);
    }

    private static bool BuildCardUpdate(string xml, string card, bool block, string fallback,
        out string updated, out string error)
    {
        object[] args = { xml, card, block, fallback, null, null };
        bool ok = (bool)_buildCardUpdate.Invoke(null, args);
        updated = (string)args[4];
        error = (string)args[5];
        return ok;
    }

    private static bool GetCardSnapshot(string xml, string card,
        out string state, out string signature, out int count, out string error)
    {
        object[] args = { xml, card, null, null, 0, null };
        bool ok = (bool)_cardSnapshot.Invoke(null, args);
        state = (string)args[2];
        signature = (string)args[3];
        count = (int)args[4];
        error = (string)args[5];
        return ok;
    }

    private static void AlcoPollingTests()
    {
        // 40. Первый запуск без чекпоинта: последняя запись не перечитывается.
        string checkpoint = string.Empty;
        int last = 5;
        var processed = new List<int>();
        AlcoPollingService service = NewPollingService(
            () => last,
            () => checkpoint,
            value => checkpoint = value,
            json => processed.Add(RecordAddress(json)),
            addr => RecordJson(addr));

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("40. первый запуск: чекпоинт = последняя запись", checkpoint == "5" && processed.Count == 0,
            $"checkpoint={checkpoint}, processed={processed.Count}");

        // 41. Перезапуск: чекпоинт совпадает с последней записью — getLog не вызывается.
        processed.Clear();
        checkpoint = "5";
        int getLogCalls = 0;
        service = NewPollingService(
            () => last,
            () => checkpoint,
            value => checkpoint = value,
            json => processed.Add(RecordAddress(json)),
            addr => { getLogCalls++; return RecordJson(addr); });

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("41. перезапуск без дублей", checkpoint == "5" && processed.Count == 0 && getLogCalls == 0,
            $"checkpoint={checkpoint}, processed={processed.Count}, getLog={getLogCalls}");

        // 42. Догонка пропущенных записей 4 и 5.
        processed.Clear();
        checkpoint = "3";
        service = NewPollingService(
            () => last,
            () => checkpoint,
            value => checkpoint = value,
            json => processed.Add(RecordAddress(json)),
            addr => RecordJson(addr));

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("42. догонка записей 4 и 5", checkpoint == "5" && processed.Count == 2 &&
            processed[0] == 4 && processed[1] == 5,
            $"checkpoint={checkpoint}, processed={string.Join(",", processed)}");

        // 43. getLog для 4 падает дважды, затем успех: запись обработана один раз.
        processed.Clear();
        checkpoint = "3";
        int attempts = 0;
        service = NewPollingService(
            () => 4,
            () => checkpoint,
            value => checkpoint = value,
            json => processed.Add(RecordAddress(json)),
            addr =>
            {
                attempts++;
                return attempts <= 2 ? "Message :timeout" : RecordJson(addr);
            });

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("43. getLog повторяется после сбоя", checkpoint == "4" && processed.Count == 1 &&
            processed[0] == 4 && attempts == 3,
            $"checkpoint={checkpoint}, processed={string.Join(",", processed)}, attempts={attempts}");

        // 44. getLog падает все попытки: чекпоинт не двигается, затем повтор.
        processed.Clear();
        checkpoint = "3";
        bool failGetLog = true;
        service = NewPollingService(
            () => 4,
            () => checkpoint,
            value => checkpoint = value,
            json => processed.Add(RecordAddress(json)),
            addr => failGetLog ? "Message :timeout" : RecordJson(addr));

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("44. при сбое getLog чекпоинт не двигается", checkpoint == "3" && processed.Count == 0,
            $"checkpoint={checkpoint}, processed={processed.Count}");

        failGetLog = false;
        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("44a. после восстановления запись дочитана", checkpoint == "4" && processed.Count == 1,
            $"checkpoint={checkpoint}, processed={processed.Count}");

        // 45. Догонка ограничена 50 записями за цикл.
        processed.Clear();
        checkpoint = "0";
        int many = 55;
        service = NewPollingService(
            () => many,
            () => checkpoint,
            value => checkpoint = value,
            json => processed.Add(RecordAddress(json)),
            addr => RecordJson(addr));

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("45. догонка не более 50 записей", checkpoint == "50" && processed.Count == 50,
            $"checkpoint={checkpoint}, processed={processed.Count}");

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("45a. остаток дочитан на следующем цикле", checkpoint == "55" && processed.Count == 55,
            $"checkpoint={checkpoint}, processed={processed.Count}");

        // 46. Адрес перезаписан: getLog(4) вернул запись 6 — не зацикливаемся.
        processed.Clear();
        checkpoint = "3";
        service = NewPollingService(
            () => 6,
            () => checkpoint,
            value => checkpoint = value,
            json => processed.Add(RecordAddress(json)),
            addr => RecordJson(addr < 4 ? addr : 6));

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("46. перезаписанный адрес не зацикливает догонку",
            checkpoint == "6" && processed.Count == 1 && processed[0] == 6,
            $"checkpoint={checkpoint}, processed={string.Join(",", processed)}");
    }

    private static AlcoPollingService NewPollingService(
        Func<int> getLast,
        Func<string> getCheckpoint,
        Action<string> saveCheckpoint,
        Action<string> processRecord,
        Func<int, string> getLogResponse)
    {
        return new AlcoPollingService(
            (request, token) =>
            {
                if (request.Contains("getLogInf"))
                    return Task.FromResult($"{{\"LastRecord\":{{\"MemAddr\":{getLast()}}}}}");

                int address = RequestAddress(request);
                return Task.FromResult(getLogResponse(address));
            },
            getCheckpoint,
            saveCheckpoint,
            (json, token) =>
            {
                processRecord(json);
                return Task.CompletedTask;
            },
            (milliseconds, token) => Task.CompletedTask,
            _ => { },
            _ => { });
    }

    private static int RequestAddress(string request)
    {
        const string marker = "\"MemAddr\":\"";
        int start = request.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return -1;

        start += marker.Length;
        int end = request.IndexOf('"', start);
        return int.Parse(request.Substring(start, end - start), CultureInfo.InvariantCulture);
    }

    private static int RecordAddress(string json)
    {
        const string marker = "\"MemAddr\":";
        int start = json.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return -1;

        start += marker.Length;
        int end = start;
        while (end < json.Length && char.IsDigit(json[end]))
            end++;
        return int.Parse(json.Substring(start, end - start), CultureInfo.InvariantCulture);
    }

    private static string RecordJson(int address)
    {
        return "{\"Records\":[{\"MemAddr\":" + address +
               ",\"Code\":4,\"Date\":\"2026-12-02\",\"Time\":\"10:00:00\",\"Result\":0.0}]}";
    }

    private static void ElementTextTests()
    {
        Check("14. GetElementText собирает текст вложенных узлов",
            ElementText("<SystemInfo><HostName>ab</HostName><IP>1.2.3.4</IP></SystemInfo>", "SystemInfo") == "ab 1.2.3.4");

        Check("15. GetElementText обрезает пробелы",
            ElementText("<X><A> v </A></X>", "X") == "v");

        Check("16. GetElementText: узел отсутствует => пустая строка",
            ElementText("<X><A>v</A></X>", "SystemInfo") == "");

        Check("17. GetElementText: битый XML => пустая строка",
            ElementText("Message :oops", "SystemInfo") == "");

        const string xxe =
            "<!DOCTYPE r [<!ENTITY ext SYSTEM \"file:///C:/Windows/win.ini\">]>" +
            "<Users><Rows><User><Name>&ext;</Name></User></Rows></Users>";
        Check("18. GetElementText: XXE => пустая строка", ElementText(xxe, "Users") == "");

        Check("19. GetElementText: null => пустая строка", ElementText(null, "SystemInfo") == "");
    }

    private static void MeasurementTests()
    {
        var myJson = new MyJson(Path.GetTempPath());

        const string code4 =
            "{\"Records\":[{\"MemAddr\":1,\"Date\":\"2026-01-01\",\"Time\":\"10:00:00\"," +
            "\"Code\":4,\"Result\":0.00,\"WiegandLSB\":0}]}";
        string[] rows4 = myJson.GetArrayResult(code4, out bool above4);
        Check("23. код 4: замер разобран, aboveThreshold=false",
            !above4 && rows4[0] == "2026-01-01" && rows4[1] == "10:00:00" && rows4[2] != null,
            string.Join("|", rows4));

        const string code5 =
            "{\"Records\":[{\"MemAddr\":2,\"Date\":\"2026-01-01\",\"Time\":\"11:00:00\"," +
            "\"Code\":5,\"Result\":1.10,\"WiegandLSB\":0}]}";
        string[] rows5 = myJson.GetArrayResult(code5, out bool above5);
        Check("24. код 5: aboveThreshold=true",
            above5 && rows5[0] == "2026-01-01" && rows5[2] != null, string.Join("|", rows5));

        const string code6 = "{\"Records\":[{\"MemAddr\":3,\"Code\":6}]}";
        string[] rows6 = myJson.GetArrayResult(code6, out bool above6);
        Check("25. код 6 не считается замером", !above6 && rows6[0] == null);

        // P2.3: различаем корректный ответ, ошибку разбора и отсутствие LastRecord.
        string last = myJson.GetCountMessage("{\"LastRecord\":{\"MemAddr\":16530}}", out string pollError);
        Check("25a. GetCountMessage: корректный ответ", last == "16530" && pollError == null,
            $"{last}|{pollError}");

        string bad = myJson.GetCountMessage("Message :Connection refused", out string badError);
        Check("25b. GetCountMessage: не-JSON отдаёт причину", bad == "" && !string.IsNullOrEmpty(badError),
            badError);

        string missing = myJson.GetCountMessage("{\"QTY\":1}", out string missingError);
        Check("25c. GetCountMessage: нет LastRecord отдаёт причину",
            missing == "" && !string.IsNullOrEmpty(missingError), missingError);

        Check("25d. нулевой замер распознаётся",
            IsZero("0.00 мг/л") && IsZero("0 мг/л") && IsZero("0,00 мг/л"));
        Check("25e. ненулевой замер не считается нулевым",
            !IsZero("0.01 мг/л") && !IsZero("1.20 мг/л") && !IsZero(""));
        Check("25f. положительный замер распознаётся",
            IsPositive("0.01 мг/л") && IsPositive("0.08 мг/л") && IsPositive("1.20 мг/л"));
        Check("25g. ноль не считается положительным",
            !IsPositive("0.00 мг/л") && !IsPositive("0 мг/л") && !IsPositive(""));
    }

    private static void DeviceEventTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-events-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var employees = new EmloeyesDB("employees") { Path = dir };
            employees.CreateDB();
            employees.ReplaceAll(new List<EmployeeCard>
            {
                new EmployeeCard
                {
                    UserName = "Иван",
                    UserAddress = "U1",
                    CardNumber = "1A0000000000000000159E04",
                    CardData = "1A0000000000000000159E04",
                    CardId = "cid1",
                    CardTemplate = "tpl1"
                }
            });

            var myJson = new MyJson(dir);

            const string cardEvent =
                "{\"Records\":[{\"MemAddr\":10,\"Date\":\"2026-12-01\",\"Time\":\"10:00:00\"," +
                "\"Code\":9,\"DescrRU\":\"Информация о карте доступа\",\"WiegandLSB\":40452}]}";
            DeviceEvent cardInfo = myJson.GetDeviceEvent(cardEvent);
            Check("30. событие 9: карта и сотрудник",
                cardInfo != null && cardInfo.Code == "9" && cardInfo.CardNumber == "40452" &&
                cardInfo.EmployeeName == "Иван" && cardInfo.Date == "2026-12-01" && cardInfo.Time == "10:00:00",
                DescribeEvent(cardInfo));

            const string interruptedEvent =
                "{\"Records\":[{\"MemAddr\":11,\"Date\":\"2026-12-01\",\"Time\":\"10:05:00\",\"Code\":10}]}";
            DeviceEvent interrupted = myJson.GetDeviceEvent(interruptedEvent);
            Check("30a. событие 10 без карты",
                interrupted != null && interrupted.Code == "10" &&
                string.IsNullOrEmpty(interrupted.CardNumber),
                DescribeEvent(interrupted));

            const string measurement =
                "{\"Records\":[{\"MemAddr\":12,\"Date\":\"2026-12-01\",\"Time\":\"10:10:00\",\"Code\":4,\"Result\":0.0}]}";
            DeviceEvent measurementEvent = myJson.GetDeviceEvent(measurement);
            Check("30b. обычный замер тоже разбирается как событие",
                measurementEvent != null && measurementEvent.Code == "4", DescribeEvent(measurementEvent));

            Check("30c. не-JSON не даёт событие", myJson.GetDeviceEvent("Message :oops") == null);

            // Проверка регрессии P1: карта ищется в employees каталога данных.
            const string measurementWithCard =
                "{\"Records\":[{\"MemAddr\":13,\"Date\":\"2026-12-01\",\"Time\":\"10:15:00\"," +
                "\"Code\":5,\"Result\":1.1,\"WiegandLSB\":40452}]}";
            string[] rows = myJson.GetArrayResult(measurementWithCard, out bool aboveThreshold);
            Check("30d. код 5: карта находится по хвосту hex",
                aboveThreshold && rows[4] == "40452" && rows[3] == "Иван",
                string.Join("|", rows));

            string[] serviceRows = myJson.GetArrayResult(cardEvent, out bool serviceAbove);
            Check("30e. событие 9 не считается замером",
                !serviceAbove && serviceRows[0] == null,
                string.Join("|", serviceRows));

            string[] userParam = employees.GetUserParam("40452");
            Check("30f. GetUserParam находит карту по хвосту hex",
                userParam != null && userParam.Length == 4 &&
                userParam[0] == "U1" && userParam[2] == "1A0000000000000000159E04" &&
                userParam[3] == "tpl1",
                userParam == null ? "null" : string.Join("|", userParam));

            Check("30g. GetNameCard по коду 40452",
                employees.GetNameCard("40452") == "Иван");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static string DescribeEvent(DeviceEvent deviceEvent)
    {
        if (deviceEvent == null)
            return "null";

        return $"{deviceEvent.Code}|{deviceEvent.Date}|{deviceEvent.Time}|" +
               $"{deviceEvent.CardNumber}|{deviceEvent.EmployeeName}|{deviceEvent.Description}";
    }

    private static void AmbiguityTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-ambiguous-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var employees = new EmloeyesDB("employees") { Path = dir };
            employees.CreateDB();
            employees.ReplaceAll(new List<EmployeeCard>
            {
                new EmployeeCard
                {
                    UserName = "Первый",
                    UserAddress = "U1",
                    CardNumber = "1A0000000000000000159E04",
                    CardData = "1A0000000000000000159E04",
                    CardId = "id1",
                    CardTemplate = "TM60"
                },
                new EmployeeCard
                {
                    UserName = "Второй",
                    UserAddress = "U2",
                    CardNumber = "1A0000000000000000259E04",
                    CardData = "1A0000000000000000259E04",
                    CardId = "id2",
                    CardTemplate = "TM60"
                }
            });

            Check("30h. неоднозначная карта: сотрудник не найден",
                employees.GetNameCard("40452") == null);
            Check("30i. неоднозначная карта: параметры не выдаются",
                employees.GetUserParam("40452") == null);

            string fullFirst = Convert.ToInt32("00159E04", 16).ToString(CultureInfo.InvariantCulture);
            string fullSecond = Convert.ToInt32("00259E04", 16).ToString(CultureInfo.InvariantCulture);
            Check("30j. полный код различает первую карту",
                employees.GetNameCard(fullFirst) == "Первый");
            Check("30k. полный код различает вторую карту",
                employees.GetNameCard(fullSecond) == "Второй");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static bool IsZero(string formattedValue)
    {
        return (bool)_isZeroMeasurement.Invoke(null, new object[] { formattedValue });
    }

    private static bool IsPositive(string formattedValue)
    {
        return (bool)_isPositiveMeasurement.Invoke(null, new object[] { formattedValue });
    }

    private static void AlcoClockTests()
    {
        string command = AlcoClockSync.BuildSetTimeCommand(new DateTime(2026, 12, 2, 13, 45, 37));
        Check("47. setTime: дата и компоненты времени",
            command.Contains("\"Date\":\"2026-12-02\"") &&
            command.Contains("\"Hours\":13") &&
            command.Contains("\"Minutes\":45") &&
            command.Contains("\"Seconds\":37"),
            command);

        const string timeJson =
            "{\"Date\":\"2026-12-02\",\"Time\":\"14:15\",\"Year\":\"2026\",\"Month\":\"12\"," +
            "\"Day\":\"02\",\"Hours\":\"14\",\"Minutes\":\"15\",\"Seconds\":\"56\"}";
        bool parsed = AlcoClockSync.TryParseDeviceTime(timeJson, out DateTime deviceTime, out string parseError);
        Check("47a. getTime разбирается", parsed && deviceTime == new DateTime(2026, 12, 2, 14, 15, 56),
            parseError);

        bool significant = AlcoClockSync.IsDriftSignificant(
            new DateTime(2026, 12, 2, 14, 15, 0), new DateTime(2026, 12, 2, 13, 45, 0), out TimeSpan drift);
        Check("47b. расхождение 30 минут значимо",
            significant && Math.Abs(drift.TotalMinutes - 30) < 1 && AlcoClockSync.FormatDrift(drift).Contains("30"),
            AlcoClockSync.FormatDrift(drift));

        Check("47c. расхождение 30 секунд не значимо",
            !AlcoClockSync.IsDriftSignificant(
                new DateTime(2026, 12, 2, 13, 45, 30), new DateTime(2026, 12, 2, 13, 45, 0), out _));

        Check("47d. режим ожидания определяется",
            AlcoClockSync.IsDeviceIdle("{\"AnalyzerStat\":{\"Code\":4}}") &&
            !AlcoClockSync.IsDeviceIdle("{\"AnalyzerStat\":{\"Code\":1}}"));

        Check("47e. ответ setTime проверяется",
            AlcoClockSync.IsSetTimeSuccess("{\"Result\":\"Ok\"}") &&
            !AlcoClockSync.IsSetTimeSuccess("{\"Result\":\"Error\"}"));
    }

    private static void WatchdogServiceTests()
    {
        bool online = false;
        string checkpoint = string.Empty;
        bool healthConnected = false;
        int healthFailures = -1;

        var service = new AlcoPollingService(
            (request, token) =>
            {
                if (!online)
                    throw new Exception("offline");
                return Task.FromResult("{\"LastRecord\":{\"MemAddr\":10}}");
            },
            () => checkpoint,
            value => checkpoint = value,
            (json, token) => Task.CompletedTask,
            (milliseconds, token) => Task.CompletedTask,
            _ => { },
            _ => { },
            (connected, failures) =>
            {
                healthConnected = connected;
                healthFailures = failures;
            });

        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("53. watchdog: ошибка опроса даёт offline",
            !healthConnected && healthFailures == 1,
            $"connected={healthConnected}, failures={healthFailures}");

        online = true;
        service.PollOnceAsync(CancellationToken.None).GetAwaiter().GetResult();
        Check("53a. watchdog: успешный опрос восстанавливает online",
            healthConnected && healthFailures == 0 && checkpoint == "10",
            $"connected={healthConnected}, failures={healthFailures}, checkpoint={checkpoint}");
    }

    private static void AlcoMemoryTests()
    {
        const string info =
            "{\"FirstRecord\":{\"MemAddr\":0,\"Date\":\"2000-00-00\"}," +
            "\"LastRecord\":{\"MemAddr\":16651,\"Date\":\"2026-12-11\"},\"QTY\":16652}";
        bool parsedInfo = AlcoMemory.TryParseLogInfo(info,
            out ulong first, out ulong last, out int quantity, out string error);

        Check("54. память: getLogInf разбирается",
            parsedInfo && first == 0 && last == 16651 && quantity == 16652,
            error);

        const string records =
            "{\"Records\":[{\"MemAddr\":16645,\"Date\":\"2026-12-09\",\"Time\":\"16:49:19\"," +
            "\"Code\":4,\"DescrRU\":\"Получен результат ниже порога\",\"Result\":0.00," +
            "\"UnitRU\":\"мг/л\",\"WiegandLSB\":4562436}]}";
        List<AlcoMemoryRecord> parsed = AlcoMemory.ParseRecords(records);

        Check("54a. память: запись getLog разбирается",
            parsed.Count == 1 &&
            parsed[0].MemAddr == "16645" &&
            parsed[0].Date == "2026-12-09" &&
            parsed[0].Code == "4" &&
            parsed[0].WiegandLsb == "4562436",
            parsed.Count == 1 ? parsed[0].MemAddr : "empty");

        string command = AlcoMemory.BuildGetLogCommand(100, 200);
        Check("54b. память: команда getLog fromAddr",
            command.Contains("\"Position\":\"fromAddr\"") &&
            command.Contains("\"MemAddr\":100") &&
            command.Contains("\"QTY\":200"),
            command);
    }

    private static void LogUserIdempotencyTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var log = new LogUsersDB("loguser-test") { Path = dir };
            log.CreateDB();

            string[] row = { "2026-12-02", "13:00:00", "0.10 мг/л", "Тест", "40452" };

            Check("48. loguser: первая запись вставлена",
                log.WriteRow(row, "100", "192.168.0.121"));
            Check("48a. loguser: дубль MemAddr того же устройства не вставляется",
                !log.WriteRow(row, "100", "192.168.0.121"));
            Check("48b. loguser: после дубля одна строка", log.CountRows() == 1);
            Check("48c. loguser: другой MemAddr вставляется",
                log.WriteRow(row, "101", "192.168.0.121") && log.CountRows() == 2);
            Check("48i. loguser: тот же MemAddr на другом устройстве разрешён",
                log.WriteRow(row, "100", "192.168.0.122") && log.CountRows() == 3);
            Check("48d. loguser: записи без MemAddr не блокируются уникальностью",
                log.WriteRow(row) && log.WriteRow(row) && log.CountRows() == 5);
            Check("48f. loguser: старые дубли удаляются, новые с MemAddr остаются",
                log.DedupeLegacyRows() == 1 && log.CountRows() == 4);

            var readRows = log.ReadRows();
            bool hasMemAddr = false;
            foreach (string[] readRow in readRows)
            {
                if (readRow.Length >= 7 && readRow[5] == "100" &&
                    readRow[6] == "192.168.0.121")
                {
                    hasMemAddr = true;
                }
            }

            Check("48g. loguser: окно получает memaddr, устройство и записи",
                readRows.Count == 4 && hasMemAddr,
                $"rows={readRows.Count}");

            Check("48h. loguser: выбор дня фильтрует записи",
                log.ReadRows("2026-12-02").Count == 4 &&
                log.ReadRows("2026-12-01").Count == 0 &&
                log.ReadDays().Count == 1);
            Check("48e. MemAddr извлекается из getLog",
                MyJson.GetMemAddr("{\"Records\":[{\"MemAddr\":16610}]}") == "16610");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void EventsIdempotencyTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-ev-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            Type eventsType = typeof(LogUsersDB).Assembly.GetType("AlcoBarrier.EventsDB", true);
            var events = (BaseSQLite)Activator.CreateInstance(eventsType, new object[] { "events" });
            events.Path = dir;
            events.CreateDB();

            MethodInfo write = eventsType.GetMethod("WriteEvent");
            MethodInfo read = eventsType.GetMethod("ReadEventList");
            string[] data =
            {
                "U1", "1A0000000000000000159E04", "1A0000000000000000159E04", "TM3"
            };

            write.Invoke(events, new object[] { data, DateTime.Now });
            write.Invoke(events, new object[] { data, DateTime.Now });
            var rows = (List<string[]>)read.Invoke(events, null);

            Check("49. events: повторная задача по той же карте не создаётся",
                rows.Count == 1, $"rows={rows.Count}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void AuditTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            const string xml = "<User><Name>Тест</Name></User>";
            string oldFile = AuditStore.SaveUserSnapshot(
                "U20648", "block", xml, DateTime.Now.AddDays(-40), dir);
            string newFile = AuditStore.SaveUserSnapshot(
                "U20648", "unblock", xml, DateTime.Now, dir);

            Check("50. аудит: снимок XML создан",
                oldFile != null && File.Exists(oldFile) && File.ReadAllText(oldFile) == xml,
                oldFile);
            Check("50a. аудит: имя содержит адрес и действие",
                oldFile != null && Path.GetFileName(oldFile).Contains("U20648") &&
                Path.GetFileName(oldFile).Contains("block"),
                oldFile == null ? "null" : Path.GetFileName(oldFile));

            File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-40));
            int removed = AuditStore.Cleanup(30, dir);

            Check("50b. аудит: старый снимок удалён, свежий остался",
                removed == 1 && !File.Exists(oldFile) && File.Exists(newFile),
                $"removed={removed}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void BasicAuthTests()
    {
        Check("51. BasicAuth: installer/installer в Base64",
            BasicAuth.ToBase64("installer", "installer") == "aW5zdGFsbGVyOmluc3RhbGxlcg==");
        Check("51a. BasicAuth: готовый заголовок",
            BasicAuth.BuildHeader("installer", "installer") ==
            "Basic aW5zdGFsbGVyOmluc3RhbGxlcg==");

        bool parsed = BasicAuth.TryParseHeader(
            "Basic aW5zdGFsbGVyOmluc3RhbGxlcg==",
            out string login, out string password);
        Check("51b. BasicAuth: заголовок разбирается обратно",
            parsed && login == "installer" && password == "installer",
            $"{login}/{password}");

        bool colon = BasicAuth.TryParseHeader(
            BasicAuth.BuildHeader("user", "p:a:ss"),
            out string colonLogin, out string colonPassword);
        Check("51c. BasicAuth: двоеточие в пароле сохраняется",
            colon && colonLogin == "user" && colonPassword == "p:a:ss",
            $"{colonLogin}/{colonPassword}");

        bool unicode = BasicAuth.TryParseHeader(
            BasicAuth.BuildHeader("Пользователь", "пароль"),
            out string unicodeLogin, out string unicodePassword);
        Check("51d. BasicAuth: кириллица",
            unicode && unicodeLogin == "Пользователь" && unicodePassword == "пароль");

        Check("51e. BasicAuth: старый формат login:password",
            BasicAuth.TryParseHeader("user:pass", out string rawLogin, out string rawPassword) &&
            rawLogin == "user" && rawPassword == "pass");
        Check("51f. BasicAuth: некорректное значение отклоняется",
            !BasicAuth.TryParseHeader("Basic !!!", out _, out _) &&
            !BasicAuth.TryParseHeader("", out _, out _));
    }

    private static void AlcoDevicesTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-devices-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var raw = new RawDb("settings") { Path = dir };
            raw.Exec("CREATE TABLE setInner (id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, IpInnerage TEXT NOT NULL, " +
                     "authorization TEXT NOT NULL, key TEXT NOT NULL, BlockHour TEXT NOT NULL, BlockMinute TEXT NOT NULL);");
            raw.Exec("INSERT INTO setInner (IpInnerage, authorization, key, BlockHour, BlockMinute) " +
                     "VALUES ('127.0.0.1', '', '', '0', '5');");
            raw.Exec("CREATE TABLE setAlco (id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, IpAddress TEXT NOT NULL);");
            raw.Exec("INSERT INTO setAlco (IpAddress) VALUES ('192.168.0.121');");

            var settings = new SettingsDB("settings") { Path = dir };
            settings.CreateDB();
            settings.SetAlcoLastRecord("777");
            settings.EnsureAlcoDevices();

            var devices = settings.GetAlcoDevices();
            Check("52. устройства: старый IP перенесён с чекпоинтом",
                devices.Count == 1 &&
                devices[0].IpAddress == "192.168.0.121" &&
                devices[0].LastRecord == "777",
                devices.Count == 1 ? $"{devices[0].IpAddress}/{devices[0].LastRecord}" : "empty");

            settings.SaveAlcoDevices(new List<AlcoDeviceSetting>
            {
                new AlcoDeviceSetting { IpAddress = "192.168.0.121", Name = "Проходная" },
                new AlcoDeviceSetting { IpAddress = "192.168.0.122", Name = "Склад" }
            });

            devices = settings.GetAlcoDevices();
            Check("52a. устройства: добавлен второй IP и имя",
                devices.Count == 2 && devices[1].IpAddress == "192.168.0.122" &&
                devices[1].Name == "Склад",
                $"devices={devices.Count}");

            settings.SaveAlcoDevices(new List<AlcoDeviceSetting>
            {
                new AlcoDeviceSetting { IpAddress = "192.168.0.122", Name = "Склад" }
            });

            Check("52b. устройства: удалённый IP скрыт, чекпоинт сохранён",
                settings.GetAlcoDevices().Count == 1 &&
                settings.GetAlcoDeviceCheckpoint("192.168.0.121") == "777");

            settings.SaveAlcoDevices(new List<AlcoDeviceSetting>
            {
                new AlcoDeviceSetting { IpAddress = "192.168.0.121", Name = "Проходная" },
                new AlcoDeviceSetting { IpAddress = "192.168.0.122", Name = "Склад" }
            });

            Check("52c. устройства: возвращённый IP сохраняет чекпоинт",
                settings.GetAlcoDevices().Count == 2 &&
                settings.GetAlcoDeviceCheckpoint("192.168.0.121") == "777");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void SettingsTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var raw = new RawDb("settings") { Path = dir };
            raw.Exec("CREATE TABLE setInner (id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, IpInnerage TEXT NOT NULL, " +
                     "authorization TEXT NOT NULL, key TEXT NOT NULL, BlockHour TEXT NOT NULL, BlockMinute TEXT NOT NULL);");
            raw.Exec("INSERT INTO setInner (IpInnerage, authorization, key, BlockHour, BlockMinute) " +
                     "VALUES ('127.0.0.1', '', '', '0', '5');");
            raw.Exec("CREATE TABLE setAlco (id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, IpAddress TEXT NOT NULL);");
            raw.Exec("INSERT INTO setAlco (IpAddress) VALUES ('127.0.0.1');");

            var settings = new SettingsDB("settings") { Path = dir };
            settings.CreateDB();

            Check("26. миграция старой базы: SyncMinutes=60", settings.GetSyncMinutes() == 60);
            Check("26a. миграция: GridRowsLimit=30", settings.GetGridRowsLimit() == 30);
            Check("26b. миграция: DataPath пуст", settings.GetDataPath() == string.Empty);
            Check("26c. миграция: Autostart включён", settings.GetAutostart());
            Check("26d. чекпоинт устройства пуст по умолчанию", settings.GetAlcoLastRecord() == string.Empty);
            Check("26f. срок хранения логов по умолчанию 30", settings.GetLogRetentionDays() == 30);
            Check("26g. синхронизация часов включена по умолчанию", settings.GetSyncDeviceClock());

            settings.SetAlcoLastRecord("16530");
            Check("26e. чекпоинт устройства сохраняется", settings.GetAlcoLastRecord() == "16530");

            settings.ReWriteSettingsInner(settings.InnerTable, "10.0.0.1", "auth", "key", "1", "30",
                "5", dir, "25", "0", "7", "0");
            settings.ReWriteSettingsAlco(settings.AlcoTable, "10.0.0.2");

            Check("27. настройки сохраняются и читаются",
                settings.GetSyncMinutes() == 5 &&
                settings.GetGridRowsLimit() == 25 &&
                settings.GetDataPath() == dir &&
                !settings.GetAutostart());

            Check("27b. ReWrite не сбрасывает чекпоинт устройства",
                settings.GetAlcoLastRecord() == "16530");

            Check("27c. срок хранения логов сохраняется", settings.GetLogRetentionDays() == 7);
            Check("27d. отключение синхронизации часов сохраняется", !settings.GetSyncDeviceClock());

            string[] inner = settings.GetSettingString(settings.InnerTable);
            Check("27a. IP и ключи сохраняются",
                inner != null && inner[0] == "10.0.0.1" && inner[1] == "auth" && inner[2] == "key");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void LogRetentionTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            string oldLog = Path.Combine(dir, "alco-" + DateTime.Today.AddDays(-31).ToString("yyyy-MM-dd") + ".log");
            string recentLog = Path.Combine(dir, "alco-" + DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd") + ".log");
            string todayLog = Path.Combine(dir, "alco-" + DateTime.Today.ToString("yyyy-MM-dd") + ".log");
            string otherFile = Path.Combine(dir, "other-2020-01-01.log");

            File.WriteAllText(oldLog, "old");
            File.WriteAllText(recentLog, "recent");
            File.WriteAllText(todayLog, "today");
            File.WriteAllText(otherFile, "other");

            int deleted = Logger.CleanupOldLogs(dir, 30);
            Check("29. лог старше 30 дней удалён", deleted == 1 && !File.Exists(oldLog), "deleted=" + deleted);
            Check("29a. свежие логи остались", File.Exists(recentLog) && File.Exists(todayLog));
            Check("29b. посторонние файлы не тронуты", File.Exists(otherFile));

            File.WriteAllText(oldLog, "old");
            int disabled = Logger.CleanupOldLogs(dir, 0);
            Check("29c. 0 отключает очистку", disabled == 0 && File.Exists(oldLog));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void LogRotationTests()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alcobarrier-loguser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        string currentMonth = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        string previousMonth = DateTime.Now.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);

        try
        {
            var legacy = new LogUsersDB("loguser") { Path = dir };
            legacy.CreateDB();
            legacy.WriteRow(new[] { previousMonth + "-05", "10:00:00", "0.10 мг/л", "Иван", "1111" });
            legacy.WriteRow(new[] { currentMonth + "-01", "11:00:00", "0.20 мг/л", "Пётр", "2222" });

            Type storeType = typeof(LogUsersDB).Assembly.GetType("AlcoBarrier.LogUsersStore", true);
            object store = Activator.CreateInstance(storeType, new object[] { dir, null });
            MethodInfo write = storeType.GetMethod("WriteRow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            Check("28. старая loguser.db разложена по месяцам",
                !File.Exists(Path.Combine(dir, "loguser.db")),
                "loguser.db остался");

            var previousDb = new LogUsersDB("loguser-" + previousMonth) { Path = dir };
            var currentDb = new LogUsersDB("loguser-" + currentMonth) { Path = dir };

            Check("28a. созданы месячные файлы",
                File.Exists(Path.Combine(dir, "loguser-" + previousMonth + ".db")) &&
                File.Exists(Path.Combine(dir, "loguser-" + currentMonth + ".db")));

            Check("28b. записи разложены по своим месяцам",
                previousDb.CountRows() == 1 && currentDb.CountRows() == 1,
                $"previous={previousDb.CountRows()}, current={currentDb.CountRows()}");

            write.Invoke(store, new object[]
            {
                new[] { currentMonth + "-02", "12:00:00", "0.00 мг/л", "Пётр", "2222" },
                "200",
                null
            });

            Check("28c. новый замер пишется в текущий месяц",
                currentDb.CountRows() == 2 && previousDb.CountRows() == 1,
                $"previous={previousDb.CountRows()}, current={currentDb.CountRows()}");

            Check("28d. резервная копия старой базы сохранена",
                Directory.GetFiles(dir, "loguser-migrated-*.db").Length == 1);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static XmlDocument Load(string xml)
    {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return document;
    }

    private static string TextOf(XmlDocument document, string xpath)
    {
        return document.SelectSingleNode(xpath)?.InnerText;
    }

    private static string AttributeOf(XmlDocument document, string xpath, string name)
    {
        return document.SelectSingleNode(xpath)?.Attributes?[name]?.Value;
    }

    private static UsersParseResult Parse(string xml)
    {
        return (UsersParseResult)_parseCards.Invoke(null, new object[] { xml });
    }

    private static string ElementText(string xml, string name)
    {
        return (string)_elementText.Invoke(null, new object[] { xml, name });
    }

    private static void Check(string name, bool ok, string details = "")
    {
        if (ok)
        {
            Console.WriteLine("PASS  " + name);
            return;
        }

        _failed++;
        Console.WriteLine("FAIL  " + name + (details.Length > 0 ? " — " + details : ""));
    }

    private static string Describe(UsersParseResult result)
    {
        if (result == null)
            return "result=null";

        string cards = string.Join("; ", result.Cards.Select(c =>
            $"{c.UserName}|{c.UserAddress}|{c.CardNumber}|{c.CardData}|{c.CardId}|{c.CardTemplate}"));

        return $"XmlParsed={result.XmlParsed}, StructureFound={result.StructureFound}, " +
               $"cards={result.Cards.Count} [{cards}], warning={result.Warning}, error={result.Error}";
    }

    /// <summary>Минимальная обёртка над BaseSQLite для создания «старой» схемы БД.</summary>
    private sealed class RawDb : BaseSQLite
    {
        public RawDb(string name) : base(name) { }

        public override string CreateDB() { return string.Empty; }

        public void Exec(string sql) { Write(sql); }
    }
}
