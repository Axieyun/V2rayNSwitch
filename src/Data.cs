using System;
using System.Collections.Generic;

namespace V2rayNSwitch
{
    /// <summary>
    /// 静态数据表。
    ///
    /// 用「分号分隔的字符串」而不是 Dictionary 字面量：
    /// 170 条时区映射写成字面量要 175 行，写成字符串只要十几行，
    /// 运行时 Split 一次的开销可以忽略（只在启动时解析）。
    /// </summary>
    internal static class Data
    {
        // IANA 时区 -> Windows 时区 ID
        const string TzPairs =
            "Asia/Tokyo|Tokyo Standard Time;Asia/Seoul|Korea Standard Time;Asia/Pyongyang|North Korea Standard Time;" +
            "Asia/Shanghai|China Standard Time;Asia/Chongqing|China Standard Time;Asia/Harbin|China Standard Time;" +
            "Asia/Urumqi|Central Asia Standard Time;Asia/Hong_Kong|China Standard Time;Asia/Macau|China Standard Time;" +
            "Asia/Taipei|Taipei Standard Time;Asia/Singapore|Singapore Standard Time;Asia/Kuala_Lumpur|Singapore Standard Time;" +
            "Asia/Manila|Singapore Standard Time;Asia/Brunei|Singapore Standard Time;Asia/Jakarta|SE Asia Standard Time;" +
            "Asia/Pontianak|SE Asia Standard Time;Asia/Bangkok|SE Asia Standard Time;Asia/Ho_Chi_Minh|SE Asia Standard Time;" +
            "Asia/Saigon|SE Asia Standard Time;Asia/Phnom_Penh|SE Asia Standard Time;Asia/Vientiane|SE Asia Standard Time;" +
            "Asia/Yangon|Myanmar Standard Time;Asia/Rangoon|Myanmar Standard Time;Asia/Dhaka|Bangladesh Standard Time;" +
            "Asia/Kathmandu|Nepal Standard Time;Asia/Colombo|Sri Lanka Standard Time;Asia/Kolkata|India Standard Time;" +
            "Asia/Calcutta|India Standard Time;Asia/Karachi|Pakistan Standard Time;Asia/Tashkent|West Asia Standard Time;" +
            "Asia/Almaty|Central Asia Standard Time;Asia/Bishkek|Central Asia Standard Time;Asia/Dushanbe|West Asia Standard Time;" +
            "Asia/Ashgabat|West Asia Standard Time;Asia/Kabul|Afghanistan Standard Time;Asia/Tehran|Iran Standard Time;" +
            "Asia/Dubai|Arabian Standard Time;Asia/Muscat|Arabian Standard Time;Asia/Riyadh|Arab Standard Time;" +
            "Asia/Kuwait|Arab Standard Time;Asia/Qatar|Arab Standard Time;Asia/Bahrain|Arab Standard Time;" +
            "Asia/Baghdad|Arabic Standard Time;Asia/Amman|Jordan Standard Time;Asia/Beirut|Syria Standard Time;" +
            "Asia/Damascus|Syria Standard Time;Asia/Jerusalem|Israel Standard Time;Asia/Tel_Aviv|Israel Standard Time;" +
            "Asia/Istanbul|Turkey Standard Time;Europe/Istanbul|Turkey Standard Time;Asia/Tbilisi|Georgian Standard Time;" +
            "Asia/Yerevan|Caucasus Standard Time;Asia/Baku|Azerbaijan Standard Time;Asia/Yekaterinburg|Ekaterinburg Standard Time;" +
            "Asia/Omsk|Omsk Standard Time;Asia/Novosibirsk|N. Central Asia Standard Time;Asia/Krasnoyarsk|North Asia Standard Time;" +
            "Asia/Irkutsk|North Asia East Standard Time;Asia/Yakutsk|Yakutsk Standard Time;Asia/Vladivostok|Vladivostok Standard Time;" +
            "Asia/Magadan|Magadan Standard Time;Asia/Kamchatka|Russia Time Zone 11;Asia/Ulaanbaatar|Ulaanbaatar Standard Time;" +
            "Europe/London|GMT Standard Time;Europe/Dublin|GMT Standard Time;Europe/Lisbon|GMT Standard Time;" +
            "Atlantic/Canary|GMT Standard Time;Europe/Paris|Romance Standard Time;Europe/Madrid|Romance Standard Time;" +
            "Europe/Barcelona|Romance Standard Time;Europe/Brussels|Romance Standard Time;Europe/Monaco|Romance Standard Time;" +
            "Europe/Amsterdam|W. Europe Standard Time;Europe/Berlin|W. Europe Standard Time;Europe/Zurich|W. Europe Standard Time;" +
            "Europe/Vienna|W. Europe Standard Time;Europe/Rome|W. Europe Standard Time;Europe/Luxembourg|W. Europe Standard Time;" +
            "Europe/Oslo|W. Europe Standard Time;Europe/Stockholm|W. Europe Standard Time;Europe/Copenhagen|W. Europe Standard Time;" +
            "Europe/Prague|Central Europe Standard Time;Europe/Budapest|Central Europe Standard Time;Europe/Belgrade|Central Europe Standard Time;" +
            "Europe/Bratislava|Central Europe Standard Time;Europe/Ljubljana|Central Europe Standard Time;Europe/Warsaw|Central European Standard Time;" +
            "Europe/Zagreb|Central European Standard Time;Europe/Sarajevo|Central European Standard Time;Europe/Skopje|Central European Standard Time;" +
            "Europe/Podgorica|Central European Standard Time;Europe/Tirane|Central European Standard Time;Europe/Athens|GTB Standard Time;" +
            "Europe/Bucharest|GTB Standard Time;Europe/Sofia|FLE Standard Time;Europe/Helsinki|FLE Standard Time;" +
            "Europe/Kiev|FLE Standard Time;Europe/Kyiv|FLE Standard Time;Europe/Riga|FLE Standard Time;" +
            "Europe/Tallinn|FLE Standard Time;Europe/Vilnius|FLE Standard Time;Europe/Chisinau|E. Europe Standard Time;" +
            "Europe/Minsk|Belarus Standard Time;Europe/Moscow|Russian Standard Time;Europe/Simferopol|Russian Standard Time;" +
            "Europe/Volgograd|Volgograd Standard Time;Europe/Samara|Russia Time Zone 3;Europe/Malta|W. Europe Standard Time;" +
            "Europe/Reykjavik|Greenwich Standard Time;Atlantic/Reykjavik|Greenwich Standard Time;America/New_York|Eastern Standard Time;" +
            "America/Toronto|Eastern Standard Time;America/Detroit|Eastern Standard Time;America/Montreal|Eastern Standard Time;" +
            "America/Chicago|Central Standard Time;America/Winnipeg|Central Standard Time;America/Mexico_City|Central Standard Time (Mexico);" +
            "America/Denver|Mountain Standard Time;America/Edmonton|Mountain Standard Time;America/Phoenix|US Mountain Standard Time;" +
            "America/Los_Angeles|Pacific Standard Time;America/Vancouver|Pacific Standard Time;America/Tijuana|Pacific Standard Time (Mexico);" +
            "America/Anchorage|Alaskan Standard Time;Pacific/Honolulu|Hawaiian Standard Time;America/Halifax|Atlantic Standard Time;" +
            "America/St_Johns|Newfoundland Standard Time;America/Sao_Paulo|E. South America Standard Time;America/Rio_de_Janeiro|E. South America Standard Time;" +
            "America/Buenos_Aires|Argentina Standard Time;America/Argentina/Buenos_Aires|Argentina Standard Time;America/Santiago|Pacific SA Standard Time;" +
            "America/Lima|SA Pacific Standard Time;America/Bogota|SA Pacific Standard Time;America/Caracas|Venezuela Standard Time;" +
            "America/La_Paz|SA Western Standard Time;America/Montevideo|Montevideo Standard Time;America/Asuncion|Paraguay Standard Time;" +
            "America/Panama|SA Pacific Standard Time;America/Costa_Rica|Central America Standard Time;America/Guatemala|Central America Standard Time;" +
            "America/Havana|Cuba Standard Time;America/Santo_Domingo|SA Western Standard Time;America/Puerto_Rico|SA Western Standard Time;" +
            "Australia/Sydney|AUS Eastern Standard Time;Australia/Melbourne|AUS Eastern Standard Time;Australia/Canberra|AUS Eastern Standard Time;" +
            "Australia/Hobart|Tasmania Standard Time;Australia/Brisbane|E. Australia Standard Time;Australia/Adelaide|Cen. Australia Standard Time;" +
            "Australia/Darwin|AUS Central Standard Time;Australia/Perth|W. Australia Standard Time;Pacific/Auckland|New Zealand Standard Time;" +
            "Pacific/Fiji|Fiji Standard Time;Pacific/Guam|West Pacific Standard Time;Pacific/Port_Moresby|West Pacific Standard Time;" +
            "Pacific/Noumea|Central Pacific Standard Time;Pacific/Tongatapu|Tonga Standard Time;Pacific/Apia|Samoa Standard Time;" +
            "Africa/Cairo|Egypt Standard Time;Africa/Johannesburg|South Africa Standard Time;Africa/Lagos|W. Central Africa Standard Time;" +
            "Africa/Nairobi|E. Africa Standard Time;Africa/Casablanca|Morocco Standard Time;Africa/Accra|Greenwich Standard Time;" +
            "Africa/Algiers|W. Central Africa Standard Time;Africa/Tunis|W. Central Africa Standard Time;UTC|UTC;" +
            "Etc/UTC|UTC;Etc/GMT|UTC";

        // 国家代码 -> 浏览器语言
        const string LangPairs =
            "JP|ja;KR|ko;KP|ko;CN|zh-CN;HK|zh-HK;MO|zh-MO;" +
            "TW|zh-TW;MN|mn;SG|en-SG;MY|ms;TH|th;VN|vi;" +
            "ID|id;PH|en-PH;BN|ms;KH|km;LA|lo;MM|my;" +
            "IN|en-IN;PK|ur;BD|bn;LK|si;NP|ne;BT|dz;" +
            "MV|dv;AF|fa;KZ|kk;UZ|uz;KG|ky;TJ|tg;" +
            "TM|tk;AE|ar;SA|ar;QA|ar;KW|ar;BH|ar;" +
            "OM|ar;IQ|ar;JO|ar;LB|ar;SY|ar;YE|ar;" +
            "PS|ar;IL|he;TR|tr;IR|fa;GE|ka;AM|hy;" +
            "AZ|az;GB|en-GB;IE|en-IE;FR|fr;DE|de;AT|de;" +
            "CH|de;LI|de;NL|nl;BE|nl;LU|lb;ES|es;" +
            "PT|pt;IT|it;MT|mt;GR|el;CY|el;SE|sv;" +
            "NO|nb;DK|da;FI|fi;IS|is;PL|pl;CZ|cs;" +
            "SK|sk;HU|hu;RO|ro;BG|bg;HR|hr;SI|sl;" +
            "RS|sr;BA|bs;ME|sr;MK|mk;AL|sq;RU|ru;" +
            "UA|uk;BY|be;MD|ro;LT|lt;LV|lv;EE|et;" +
            "US|en-US;CA|en-CA;MX|es-MX;GT|es;CR|es;PA|es;" +
            "CU|es;DO|es;PR|es;HN|es;SV|es;NI|es;" +
            "BZ|en;JM|en;TT|en;HT|fr;BR|pt-BR;AR|es-AR;" +
            "CL|es-CL;CO|es-CO;PE|es-PE;VE|es-VE;EC|es;BO|es;" +
            "PY|es;UY|es;GY|en;SR|nl;AU|en-AU;NZ|en-NZ;" +
            "FJ|en-FJ;PG|en-PG;GU|en-GU;NC|fr;WS|sm;TO|to;" +
            "ZA|en-ZA;EG|ar;NG|en-NG;KE|sw;ET|am;GH|en-GH;" +
            "TZ|sw;UG|sw;MA|ar;DZ|ar;TN|ar;LY|ar;" +
            "SN|fr;CI|fr;CM|fr;MU|en;MG|mg";

        static Dictionary<string, string> Parse(string packed)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in packed.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var i = pair.IndexOf('|');
                if (i > 0 && i < pair.Length - 1)
                    d[pair.Substring(0, i)] = pair.Substring(i + 1);
            }
            return d;
        }

        public static readonly Dictionary<string, string> TzMap = Parse(TzPairs);
        public static readonly Dictionary<string, string> CountryLang = Parse(LangPairs);

        /// <summary>
        /// 国家代码 → IANA 时区。用于「只拿到国家、没拿到城市」的场景
        /// （比如 Claude 出口探测只回 loc=JP，没有具体城市）。
        ///
        /// 一个国家有多个时区的，取人口/网络最集中的那个：
        ///   US → America/New_York（东部，覆盖最多人口）
        ///   RU → Europe/Moscow
        ///   AU → Australia/Sydney
        /// </summary>
        public static string TzForCountry(string cc)
        {
            if (string.IsNullOrEmpty(cc)) return null;
            string tz;
            return CountryTz.TryGetValue(cc.ToUpperInvariant(), out tz) ? tz : null;
        }

        static readonly Dictionary<string, string> CountryTz =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "JP", "Asia/Tokyo" },       { "KR", "Asia/Seoul" },
            { "CN", "Asia/Shanghai" },    { "HK", "Asia/Hong_Kong" },
            { "TW", "Asia/Taipei" },      { "MO", "Asia/Macau" },
            { "SG", "Asia/Singapore" },   { "MY", "Asia/Kuala_Lumpur" },
            { "TH", "Asia/Bangkok" },     { "VN", "Asia/Ho_Chi_Minh" },
            { "ID", "Asia/Jakarta" },     { "PH", "Asia/Manila" },
            { "IN", "Asia/Kolkata" },     { "PK", "Asia/Karachi" },
            { "BD", "Asia/Dhaka" },       { "LK", "Asia/Colombo" },
            { "NP", "Asia/Kathmandu" },   { "MM", "Asia/Yangon" },
            { "KH", "Asia/Phnom_Penh" },  { "LA", "Asia/Vientiane" },
            { "MN", "Asia/Ulaanbaatar" }, { "KZ", "Asia/Almaty" },

            { "AE", "Asia/Dubai" },       { "SA", "Asia/Riyadh" },
            { "QA", "Asia/Qatar" },       { "KW", "Asia/Kuwait" },
            { "BH", "Asia/Bahrain" },     { "OM", "Asia/Muscat" },
            { "JO", "Asia/Amman" },       { "LB", "Asia/Beirut" },
            { "IL", "Asia/Jerusalem" },   { "TR", "Europe/Istanbul" },
            { "IR", "Asia/Tehran" },      { "IQ", "Asia/Baghdad" },

            { "GB", "Europe/London" },    { "IE", "Europe/Dublin" },
            { "FR", "Europe/Paris" },     { "DE", "Europe/Berlin" },
            { "NL", "Europe/Amsterdam" }, { "BE", "Europe/Brussels" },
            { "LU", "Europe/Luxembourg" },{ "CH", "Europe/Zurich" },
            { "AT", "Europe/Vienna" },    { "IT", "Europe/Rome" },
            { "ES", "Europe/Madrid" },    { "PT", "Europe/Lisbon" },
            { "SE", "Europe/Stockholm" }, { "NO", "Europe/Oslo" },
            { "DK", "Europe/Copenhagen" },{ "FI", "Europe/Helsinki" },
            { "IS", "Atlantic/Reykjavik" },{ "PL", "Europe/Warsaw" },
            { "CZ", "Europe/Prague" },    { "SK", "Europe/Bratislava" },
            { "HU", "Europe/Budapest" },  { "RO", "Europe/Bucharest" },
            { "BG", "Europe/Sofia" },     { "GR", "Europe/Athens" },
            { "HR", "Europe/Zagreb" },    { "SI", "Europe/Ljubljana" },
            { "RS", "Europe/Belgrade" },  { "UA", "Europe/Kiev" },
            { "RU", "Europe/Moscow" },    { "BY", "Europe/Minsk" },
            { "LT", "Europe/Vilnius" },   { "LV", "Europe/Riga" },
            { "EE", "Europe/Tallinn" },   { "MT", "Europe/Malta" },
            { "CY", "Asia/Nicosia" },

            { "US", "America/New_York" }, { "CA", "America/Toronto" },
            { "MX", "America/Mexico_City" },{ "BR", "America/Sao_Paulo" },
            { "AR", "America/Argentina/Buenos_Aires" },{ "CL", "America/Santiago" },
            { "CO", "America/Bogota" },   { "PE", "America/Lima" },
            { "VE", "America/Caracas" },  { "EC", "America/Guayaquil" },
            { "UY", "America/Montevideo" },{ "PY", "America/Asuncion" },
            { "BO", "America/La_Paz" },   { "CR", "America/Costa_Rica" },
            { "PA", "America/Panama" },   { "GT", "America/Guatemala" },
            { "DO", "America/Santo_Domingo" },{ "CU", "America/Havana" },

            { "AU", "Australia/Sydney" }, { "NZ", "Pacific/Auckland" },
            { "FJ", "Pacific/Fiji" },     { "PG", "Pacific/Port_Moresby" },

            { "ZA", "Africa/Johannesburg" },{ "NG", "Africa/Lagos" },
            { "KE", "Africa/Nairobi" },   { "EG", "Africa/Cairo" },
            { "MA", "Africa/Casablanca" },{ "TN", "Africa/Tunis" },
            { "DZ", "Africa/Algiers" },   { "ET", "Africa/Addis_Ababa" },
            { "GH", "Africa/Accra" },     { "TZ", "Africa/Dar_es_Salaam" },
            { "UG", "Africa/Kampala" },   { "SN", "Africa/Dakar" },
        };
    }
}