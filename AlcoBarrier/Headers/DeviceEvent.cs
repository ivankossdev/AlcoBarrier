namespace AlcoBarrier
{
    /// <summary>
    /// Событие из памяти алкотестера (одна запись getLog), включая служебные события.
    /// ДОБАВЛЕНО (P2.4): используется для событий 9 и 10, которые не являются замерами,
    /// но могут содержать код карты (Wiegand) и пишутся только в лог.
    /// </summary>
    public sealed class DeviceEvent
    {
        /// <summary>Основной код события по таблице 14 протокола.</summary>
        public string Code { get; set; }

        /// <summary>Описание события от устройства (DescrRU), может отсутствовать.</summary>
        public string Description { get; set; }

        public string Date { get; set; }

        public string Time { get; set; }

        /// <summary>Код карты, если устройство его передало (WiegandLSB/MSB).</summary>
        public string CardNumber { get; set; }

        /// <summary>Сотрудник из employees, если карта найдена.</summary>
        public string EmployeeName { get; set; }
    }
}
