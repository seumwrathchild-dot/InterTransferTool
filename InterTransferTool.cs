using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace InterTransferTool
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 16;

            if (args != null && args.Length > 0 && string.Equals(args[0], "--selftest", StringComparison.OrdinalIgnoreCase))
            {
                string reportPath = args.Length > 1 ? args[1] : null;
                return SelfTestRunner.Run(reportPath);
            }

            try
            {
                using (LocalWebAppHost host = new LocalWebAppHost())
                {
                    host.Start();
                    LaunchAppWindowAndWait(host);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to start Inter-Transfer Monitor:\n\n" + ex.Message, "Startup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            return 0;
        }

        private static void LaunchAppWindowAndWait(LocalWebAppHost host)
        {
            string browserExe = FindAppBrowser();
            if (!string.IsNullOrEmpty(browserExe))
            {
                string profileDir = Path.Combine(Path.GetTempPath(), "InterTransferMonitor_BrowserProfile_" + Process.GetCurrentProcess().Id);
                try { Directory.CreateDirectory(profileDir); } catch { }

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = browserExe;
                psi.Arguments = string.Format(
                    CultureInfo.InvariantCulture,
                    "--app={0} --user-data-dir=\"{1}\" --no-first-run --no-default-browser-check --window-size=1460,860",
                    host.Url,
                    profileDir);
                psi.UseShellExecute = false;

                using (Process proc = Process.Start(psi))
                {
                    while (!host.IsShutdownRequested)
                    {
                        if (proc != null && proc.HasExited)
                        {
                            break;
                        }
                        Thread.Sleep(250);
                    }
                }

                try
                {
                    if (Directory.Exists(profileDir))
                    {
                        Directory.Delete(profileDir, true);
                    }
                }
                catch { }
            }
            else
            {
                Process.Start(host.Url);
                while (!host.IsShutdownRequested)
                {
                    Thread.Sleep(250);
                }
            }
        }

        private static string FindAppBrowser()
        {
            string[] candidates = new string[]
            {
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe"
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                {
                    return candidates[i];
                }
            }
            return null;
        }
    }

    #region SomConfig & SomApiClient

    internal static class SomConfig
    {
        public const string BaseUrl = "https://rxplavmvgqjsodfqmanx.supabase.co";
        public const string AnonKey = "sb_publishable_Vm6e_41VSxG1UhWCQZDVWg_Xifs-L0y";
        public const string ClientVersion = "v10.34";

        public static readonly KeyValuePair<string, string>[] ProductGroups = new KeyValuePair<string, string>[]
        {
            new KeyValuePair<string, string>("computer", "COMPUTER"),
            new KeyValuePair<string, string>("ebike", "E-BIKE"),
            new KeyValuePair<string, string>("ips", "IPS"),
            new KeyValuePair<string, string>("cellphone", "CELLPHONE")
        };
    }

    internal sealed class SomAuthException : Exception
    {
        public SomAuthException(string message) : base(message) { }
    }

    internal sealed class SomLoginResult
    {
        public string Token { get; set; }
        public string Username { get; set; }
        public string Role { get; set; }
    }

    internal sealed class PartsPendingPayload
    {
        public List<Dictionary<string, object>> P1Output { get; set; }
        public DateTime? LastCalculatedAt { get; set; }
        public string LastCalculatedText { get; set; }
        public string LoadMethod { get; set; }
    }

    internal sealed class SomApiClient
    {
        private static JavaScriptSerializer CreateSerializer()
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            js.RecursionLimit = 256;
            return js;
        }

        public SomLoginResult Login(string username, string password, string productGroup)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            {
                throw new InvalidOperationException("Enter both Login ID and Password.");
            }

            Dictionary<string, object> args = new Dictionary<string, object>();
            args["p_product_group"] = productGroup;
            args["p_username"] = username.Trim();
            args["p_password"] = password;
            args["p_client_version"] = SomConfig.ClientVersion;

            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["p_action"] = "login";
            payload["p_args"] = args;

            object raw = PostJson(SomConfig.BaseUrl + "/rest/v1/rpc/som_rpc", payload, 25000);
            Dictionary<string, object> dict = raw as Dictionary<string, object>;
            if (dict == null)
            {
                throw new InvalidOperationException("Unexpected login response from server.");
            }

            ThrowIfRpcError(dict, 200);

            string token = GetString(dict, "token");
            if (string.IsNullOrEmpty(token))
            {
                throw new InvalidOperationException("Sign-in succeeded without a session token.");
            }

            SomLoginResult result = new SomLoginResult();
            result.Token = token;
            result.Username = GetString(dict, "username");
            result.Role = GetString(dict, "role");
            return result;
        }

        public PartsPendingPayload FetchPartsPendingSnapshot(string token, string productGroup, Action<string> progressCallback)
        {
            if (string.IsNullOrEmpty(token))
            {
                throw new SomAuthException("Session token is missing. Please sign in.");
            }

            PartsPendingPayload modular = TryFetchViaModules(token, productGroup, progressCallback);
            if (modular != null && modular.P1Output != null)
            {
                return modular;
            }

            if (progressCallback != null)
            {
                progressCallback("Loading full workspace state (" + productGroup.ToUpperInvariant() + ")...");
            }

            Dictionary<string, object> args = new Dictionary<string, object>();
            args["p_product_group"] = productGroup;
            args["p_token"] = token;
            args["p_client_version"] = SomConfig.ClientVersion;

            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["p_action"] = "load_state";
            payload["p_args"] = args;

            object raw = PostJson(SomConfig.BaseUrl + "/rest/v1/rpc/som_rpc", payload, 75000);
            Dictionary<string, object> dict = raw as Dictionary<string, object>;
            if (dict == null)
            {
                throw new InvalidOperationException("Unexpected state response from server.");
            }

            ThrowIfRpcError(dict, 200);

            object dataObj;
            if (!dict.TryGetValue("data", out dataObj) || dataObj == null)
            {
                throw new InvalidOperationException("Workspace snapshot data is empty.");
            }

            Dictionary<string, object> snapshot = UnwrapDataContainer(dataObj);
            return BuildPayloadFromSnapshot(snapshot, "som_load_state");
        }

        private PartsPendingPayload TryFetchViaModules(string token, string productGroup, Action<string> progressCallback)
        {
            try
            {
                if (progressCallback != null)
                {
                    progressCallback("Checking module manifest (" + productGroup.ToUpperInvariant() + ")...");
                }

                Dictionary<string, object> manifestArgs = new Dictionary<string, object>();
                manifestArgs["p_product_group"] = productGroup;
                manifestArgs["p_token"] = token;
                manifestArgs["p_client_version"] = SomConfig.ClientVersion;

                Dictionary<string, object> manifestPayload = new Dictionary<string, object>();
                manifestPayload["p_args"] = manifestArgs;

                object rawManifest = PostJson(SomConfig.BaseUrl + "/rest/v1/rpc/som_load_modules_manifest", manifestPayload, 20000);
                Dictionary<string, object> manifest = rawManifest as Dictionary<string, object>;
                if (manifest == null)
                {
                    return null;
                }

                ThrowIfRpcError(manifest, 200);

                object okObj;
                if (!manifest.TryGetValue("ok", out okObj) || !(okObj is bool) || !((bool)okObj))
                {
                    return null;
                }

                object modsObj;
                if (!manifest.TryGetValue("modules", out modsObj))
                {
                    return null;
                }

                Dictionary<string, object> mods = modsObj as Dictionary<string, object>;
                if (mods == null || mods.Count == 0)
                {
                    return null;
                }

                List<string> orderedKeys = OrderModuleKeys(mods.Keys);
                Dictionary<string, object> combined = new Dictionary<string, object>();
                bool foundP1Output = false;
                bool foundLastCalc = false;

                for (int i = 0; i < orderedKeys.Count; i++)
                {
                    string modKey = orderedKeys[i];
                    if (foundP1Output && foundLastCalc)
                    {
                        break;
                    }
                    if (foundP1Output && modKey != "core" && modKey != "meta")
                    {
                        break;
                    }

                    if (progressCallback != null)
                    {
                        progressCallback("Loading '" + modKey + "' module (" + productGroup.ToUpperInvariant() + ")...");
                    }

                    Dictionary<string, object> modArgs = new Dictionary<string, object>();
                    modArgs["p_product_group"] = productGroup;
                    modArgs["p_token"] = token;
                    modArgs["p_module"] = modKey;
                    modArgs["p_client_version"] = SomConfig.ClientVersion;

                    Dictionary<string, object> modPayload = new Dictionary<string, object>();
                    modPayload["p_args"] = modArgs;

                    object rawMod = PostJson(SomConfig.BaseUrl + "/rest/v1/rpc/som_load_module", modPayload, 45000);
                    Dictionary<string, object> modRes = rawMod as Dictionary<string, object>;
                    if (modRes == null)
                    {
                        continue;
                    }

                    ThrowIfRpcError(modRes, 200);

                    object modOk;
                    if (!modRes.TryGetValue("ok", out modOk) || !(modOk is bool) || !((bool)modOk))
                    {
                        continue;
                    }

                    object modDataObj;
                    if (!modRes.TryGetValue("data", out modDataObj) || modDataObj == null)
                    {
                        continue;
                    }

                    Dictionary<string, object> modDict = UnwrapDataContainer(modDataObj);
                    if (modDict == null)
                    {
                        continue;
                    }

                    foreach (KeyValuePair<string, object> kv in modDict)
                    {
                        combined[kv.Key] = kv.Value;
                    }

                    if (combined.ContainsKey("p1Output"))
                    {
                        foundP1Output = true;
                    }
                    if (combined.ContainsKey("lastCalc"))
                    {
                        foundLastCalc = true;
                    }
                }

                if (!foundP1Output)
                {
                    return null;
                }

                return BuildPayloadFromSnapshot(combined, "som_load_module");
            }
            catch (SomAuthException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static List<string> OrderModuleKeys(IEnumerable<string> keys)
        {
            List<string> available = new List<string>(keys);
            List<string> ordered = new List<string>();
            string[] priority = new string[] { "parts", "core", "meta" };

            for (int i = 0; i < priority.Length; i++)
            {
                for (int j = 0; j < available.Count; j++)
                {
                    if (string.Equals(available[j], priority[i], StringComparison.OrdinalIgnoreCase) && !ordered.Contains(available[j]))
                    {
                        ordered.Add(available[j]);
                    }
                }
            }

            for (int j = 0; j < available.Count; j++)
            {
                if (!ordered.Contains(available[j]))
                {
                    ordered.Add(available[j]);
                }
            }

            return ordered;
        }

        private static Dictionary<string, object> UnwrapDataContainer(object dataObj)
        {
            Dictionary<string, object> dict = dataObj as Dictionary<string, object>;
            if (dict == null)
            {
                return null;
            }

            if (dict.ContainsKey("encoding") && dict.ContainsKey("data"))
            {
                return DecodeSnapshotEnvelope(dict);
            }

            return dict;
        }

        public static Dictionary<string, object> DecodeSnapshotEnvelope(Dictionary<string, object> envelope)
        {
            if (envelope == null)
            {
                throw new InvalidOperationException("Snapshot envelope is null.");
            }

            object rawData;
            if (!envelope.TryGetValue("data", out rawData) || rawData == null)
            {
                throw new InvalidOperationException("Snapshot envelope data is empty or unavailable.");
            }

            string encoding = GetString(envelope, "encoding");
            if (string.Equals(encoding, "json", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(encoding))
            {
                if (rawData is Dictionary<string, object>)
                {
                    return (Dictionary<string, object>)rawData;
                }
                string rawJson = rawData as string;
                if (rawJson != null)
                {
                    return CreateSerializer().DeserializeObject(rawJson) as Dictionary<string, object>;
                }
                throw new InvalidOperationException("Unsupported JSON envelope payload type.");
            }

            string b64 = rawData as string;
            if (string.IsNullOrEmpty(b64))
            {
                throw new InvalidOperationException("Encoded snapshot payload is empty.");
            }

            byte[] bytes = Convert.FromBase64String(b64);
            string jsonText;

            if (string.Equals(encoding, "gzip-base64-json", StringComparison.OrdinalIgnoreCase))
            {
                using (MemoryStream inStream = new MemoryStream(bytes))
                using (GZipStream gz = new GZipStream(inStream, CompressionMode.Decompress))
                using (StreamReader reader = new StreamReader(gz, Encoding.UTF8))
                {
                    jsonText = reader.ReadToEnd();
                }
            }
            else if (string.Equals(encoding, "base64-json", StringComparison.OrdinalIgnoreCase))
            {
                jsonText = Encoding.UTF8.GetString(bytes);
            }
            else
            {
                throw new InvalidOperationException("Unsupported snapshot encoding: " + encoding);
            }

            Dictionary<string, object> decoded = CreateSerializer().DeserializeObject(jsonText) as Dictionary<string, object>;
            if (decoded == null)
            {
                throw new InvalidOperationException("Decoded snapshot is not a JSON object.");
            }
            return decoded;
        }

        private static PartsPendingPayload BuildPayloadFromSnapshot(Dictionary<string, object> snapshot, string loadMethod)
        {
            if (snapshot == null)
            {
                throw new InvalidOperationException("Snapshot object is null.");
            }

            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            object p1Obj;
            if (snapshot.TryGetValue("p1Output", out p1Obj) && p1Obj != null)
            {
                IEnumerable seq = p1Obj as IEnumerable;
                if (seq != null && !(p1Obj is string))
                {
                    foreach (object item in seq)
                    {
                        Dictionary<string, object> row = item as Dictionary<string, object>;
                        if (row != null)
                        {
                            rows.Add(DeserializeSnapshotRow(row));
                        }
                    }
                }
            }

            DateTime? lastCalcAt = null;
            string lastCalcText = "—";
            object lcObj;
            if (snapshot.TryGetValue("lastCalc", out lcObj) && lcObj != null)
            {
                object rawSlot = null;
                Dictionary<string, object> lcDict = lcObj as Dictionary<string, object>;
                if (lcDict != null)
                {
                    if (!lcDict.TryGetValue("1", out rawSlot))
                    {
                        lcDict.TryGetValue("parts", out rawSlot);
                    }
                }
                else
                {
                    ArrayList lcArr = lcObj as ArrayList;
                    if (lcArr != null && lcArr.Count > 1)
                    {
                        rawSlot = lcArr[1];
                    }
                    else
                    {
                        object[] lcObjArr = lcObj as object[];
                        if (lcObjArr != null && lcObjArr.Length > 1)
                        {
                            rawSlot = lcObjArr[1];
                        }
                    }
                }

                if (rawSlot != null)
                {
                    DateTime parsed;
                    if (InterTransferProcessor.TryParseDate(rawSlot, out parsed))
                    {
                        lastCalcAt = parsed;
                        lastCalcText = parsed.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
                    }
                    else
                    {
                        string rawStr = Convert.ToString(rawSlot, CultureInfo.InvariantCulture);
                        if (!string.IsNullOrWhiteSpace(rawStr))
                        {
                            lastCalcText = rawStr;
                        }
                    }
                }
            }

            PartsPendingPayload result = new PartsPendingPayload();
            result.P1Output = rows;
            result.LastCalculatedAt = lastCalcAt;
            result.LastCalculatedText = lastCalcText;
            result.LoadMethod = loadMethod;
            return result;
        }

        private static Dictionary<string, object> DeserializeSnapshotRow(Dictionary<string, object> row)
        {
            Dictionary<string, object> copy = new Dictionary<string, object>(row.Count);
            foreach (KeyValuePair<string, object> kv in row)
            {
                object v = kv.Value;
                Dictionary<string, object> dateWrap = v as Dictionary<string, object>;
                if (dateWrap != null && dateWrap.ContainsKey("__date"))
                {
                    DateTime dt;
                    if (InterTransferProcessor.TryParseDate(dateWrap["__date"], out dt))
                    {
                        copy[kv.Key] = dt;
                    }
                    else
                    {
                        copy[kv.Key] = dateWrap["__date"];
                    }
                }
                else
                {
                    copy[kv.Key] = v;
                }
            }
            return copy;
        }

        private static object PostJson(string url, object bodyObj, int timeoutMs)
        {
            JavaScriptSerializer js = CreateSerializer();
            string jsonBody = js.Serialize(bodyObj);
            byte[] data = Encoding.UTF8.GetBytes(jsonBody);

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Accept = "application/json";
            req.Headers["apikey"] = SomConfig.AnonKey;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.ContentLength = data.Length;

            using (Stream reqStream = req.GetRequestStream())
            {
                reqStream.Write(data, 0, data.Length);
            }

            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream respStream = resp.GetResponseStream())
                using (StreamReader reader = new StreamReader(respStream, Encoding.UTF8))
                {
                    string text = reader.ReadToEnd();
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return null;
                    }
                    return js.DeserializeObject(text);
                }
            }
            catch (WebException ex)
            {
                int statusCode = 0;
                string errBody = null;
                HttpWebResponse errResp = ex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    statusCode = (int)errResp.StatusCode;
                    try
                    {
                        using (Stream errStream = errResp.GetResponseStream())
                        {
                            if (errStream != null)
                            {
                                using (StreamReader reader = new StreamReader(errStream, Encoding.UTF8))
                                {
                                    errBody = reader.ReadToEnd();
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (!string.IsNullOrWhiteSpace(errBody))
                {
                    try
                    {
                        Dictionary<string, object> parsedErr = js.DeserializeObject(errBody) as Dictionary<string, object>;
                        if (parsedErr != null)
                        {
                            ThrowIfRpcError(parsedErr, statusCode);
                        }
                    }
                    catch (SomAuthException)
                    {
                        throw;
                    }
                    catch (InvalidOperationException)
                    {
                        throw;
                    }
                    catch { }
                    throw new InvalidOperationException("HTTP " + statusCode + ": " + errBody);
                }

                throw new InvalidOperationException("Network error (" + statusCode + "): " + ex.Message, ex);
            }
        }

        private static void ThrowIfRpcError(Dictionary<string, object> body, int statusCode)
        {
            if (body == null)
            {
                return;
            }

            string msg = GetString(body, "message");
            string err = GetString(body, "error");
            string hint = GetString(body, "hint");

            string combined = !string.IsNullOrEmpty(msg) ? msg : (!string.IsNullOrEmpty(err) ? err : hint);
            if (string.IsNullOrEmpty(combined))
            {
                if (statusCode >= 400)
                {
                    throw new InvalidOperationException("Database error (" + statusCode + ").");
                }
                return;
            }

            if (combined.IndexOf("AUTH_DISABLED", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new SomAuthException("This account was disabled.");
            }
            if (combined.IndexOf("AUTH_REQUIRED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                combined.IndexOf("AUTH_EXPIRED", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new SomAuthException("Your session has ended. Please sign in again.");
            }

            if (body.ContainsKey("error") || statusCode >= 400)
            {
                throw new InvalidOperationException(combined);
            }
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            object val;
            if (dict != null && dict.TryGetValue(key, out val) && val != null)
            {
                return Convert.ToString(val, CultureInfo.InvariantCulture);
            }
            return "";
        }
    }

    #endregion

    #region CsmNameNormalizer

    internal static class CsmNameNormalizer
    {
        private static readonly Dictionary<string, string> ExactToCanonicalKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> CanonicalKeyToDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> SlugAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static CsmNameNormalizer()
        {
            Register("central", "Central Service Point",
                "Central Service Point", "CSM, Central Digitech", "DCSM Central Service Point");

            Register("comilla", "CSM, Comilla",
                "CSM, Comilla", "CSM, Comilla Digitech", "CSM Cumilla Touch Point", "DCSM Comillah");

            Register("masterbari", "CSM, Masterbari",
                "CSM, Masterbari", "CSM, Masterbari Digitech", "CSM Masterbari Digitech", "DCSM Masterbari");

            Register("ashulia", "CSM, Ashulia",
                "CSM, Ashulia", "CSM, Ashulia Digitech", "DCSM Ashulia");

            Register("bbaria", "CSM, B.Baria",
                "CSM, B.Baria", "CSM, B.Baria (Cellular Phone)", "CSM, B.Baria Digitech", "DCSM B.Baria");

            Register("bagerhat", "CSM, Bagerhat",
                "CSM, Bagerhat", "CSM, Bagerhat Digitech", "DCSM Bagerhat");

            Register("barisal", "CSM, Barisal",
                "CSM, Barisal", "CSM, Barisal Digitech", "DCSM Barisal");

            Register("bhola", "CSM, Bhola",
                "CSM, Bhola", "CSM, Bhola Digitech", "DCSM Bhola");

            Register("bogra", "CSM, Bogra",
                "CSM, Bogra", "CSM, Bogra Digitech", "DCSM Bogra");

            Register("chandpur", "CSM, Chandpur",
                "CSM, Chandpur", "CSM, Chandpur Digitech", "CSM Chandpur", "DCSM Chandpur");

            Register("chapainawabganj", "CSM, Chapainawabganj",
                "CSM, Chapainawabganj", "CSM, Chapainawabganj Digitech", "DCSM Chapai Nawabganj");

            Register("agrabad", "CSM, Chittagong (Cellular Phone)",
                "CSM, Chittagong (Cellular Phone)", "CSM, CTG (Agrabad)", "DCSM Agrabad");

            Register("chowmohani", "CSM, Chowmohani",
                "CSM, Chowmohani", "CSM, Chowmohani Digitech", "DCSM Chowmohani");

            Register("chuadanga", "CSM, Chuadanga",
                "CSM, Chuadanga", "CSM, Chuadanga Digitech", "DCSM Chuadanga");

            Register("coxsbazar", "CSM, Cox's Bazar",
                "CSM, Cox's Bazar", "CSM, Coxs Bazar Digitech", "CSM, Cox's Bazar Digitech", "DCSM Coxs Bazar");

            Register("ctgroad", "CSM, CTG Road",
                "CSM, CTG Road", "CSM, CTG Road Digitech", "DCSM CTG Road");

            Register("ctgoxygen", "CSM, Ctg. (Oxygen)",
                "CSM, Ctg. (Oxygen)", "DCSM Ctg (Oxyzen)");

            Register("dinajpur", "CSM, Dinajpur",
                "CSM, Dinajpur", "CSM, Dinajpur Digitech", "DCSM Dinajpur");

            Register("faridpur", "CSM, Faridpur",
                "CSM, Faridpur", "CSM, Faridpur Digitech", "DCSM Faridpur");

            Register("feni", "CSM, Feni",
                "CSM, Feni", "CSM, Feni Digitech", "DCSM Feni");

            Register("gaibandha", "CSM, Gaibandha",
                "CSM, Gaibandha Digitech", "DCSM Gaibandha");

            Register("gazipur", "CSM, Gazipur (Cellular Phone)",
                "CSM, Gazipur (Cellular Phone)", "DCSM Gazipur");

            Register("gopalgonj", "CSM, Gopalgonj",
                "CSM, Gopalgonj", "CSM, Gopalgonj Digitech", "DCSM Gopalgonj");

            Register("gouripur", "CSM, Gouripur",
                "CSM, Gouripur", "CSM, Gouripur Digitech", "DCSM Gouripur");

            Register("habiganj", "CSM, Habigonj",
                "CSM, Habigonj", "CSM, Habigonj Digitech", "DCSM Habiganj");

            Register("jamalpur", "CSM, Jamalpur",
                "CSM, Jamalpur", "CSM, Jamalpur Digitech", "DCSM Jamalpur");

            Register("jessore", "CSM, Jessore",
                "CSM, Jessore", "CSM, Jessore Digitech", "DCSM Jessore");

            Register("jhenaidah", "CSM, Jhenaidah",
                "CSM, Jhenaidah", "CSM, Jhenaidah Digitech", "DCSM Jhenaidah");

            Register("joypurhat", "CSM, Joypurhat",
                "CSM, Joypurhat", "CSM, Joypurhat Digitech", "DCSM Joypurhat");

            Register("kaliakoir", "CSM, Kaliakoir",
                "CSM, Kaliakoir", "CSM, Kaliakoir Digitech", "DCSM Kaliakoir");

            Register("keranigonj", "CSM, Keranigonj",
                "CSM, Keraniganj Digitech", "CSM, Keranigonj", "CSM, Keranigonj Digitech", "DCSM Keranigonj");

            Register("khagrachari", "CSM, Khagrachari",
                "CSM, Khagrachari", "CSM, Khagrachari Digitech", "DCSM Khagrachari");

            Register("khilgaon", "CSM, Khilgaon",
                "CSM, Khilgaon", "CSM, Khilgaon Digitech", "DCSM Khilgaon");

            Register("khulna", "CSM, Khulna",
                "CSM, Khulna", "CSM, Khulna Digitech", "DCSM Khulna");

            Register("kishorganj", "CSM, Kishoregonj",
                "CSM, Kishoregonj", "CSM, Kishoregonj Digitech", "CSM, Kishorgonj Digitech", "DCSM Kishorganj");

            Register("kurigram", "CSM, Kurigram",
                "CSM, Kurigram", "CSM, Kurigram Digitech", "DCSM Kurigram");

            Register("kuril", "CSM, Kuril",
                "CSM, Kuril", "CSM, Kuril Digitech", "DCSM Kuril");

            Register("kustia", "CSM, Kushtia",
                "CSM, Kushtia", "CSM, Kushtia Digitech", "DCSM Kustia");

            Register("lalmonirhat", "CSM, Lalmonirhat",
                "CSM, Lalmonirhat", "CSM, Lalmonirhat Digitech", "DCSM Lalmonirhat");

            Register("laxmipur", "CSM, Laxmipur",
                "CSM, Laxmipur", "CSM, Laxmipur Digitech", "DCSM Laxmipur");

            Register("lohagara", "CSM, Lohagara",
                "CSM, Lohagara", "CSM, Lohagara Digitech", "DCSM Lohagara");

            Register("madaripur", "CSM, Madaripur",
                "CSM, Madaripur", "CSM, Madaripur Digitech", "DCSM Madaripur");

            Register("madhupur", "CSM, Madhupur",
                "CSM, Madhupur", "CSM, Madhupur Digitech", "DCSM Madhupur");

            Register("manikganj", "CSM, Manikgonj",
                "CSM, Manikgonj", "CSM, Manikgonj Digitech", "DCSM Manikganj");

            Register("maulvibazar", "CSM, Maulvibazar",
                "CSM, Maulvibazar", "CSM, Maulvibazar Digitech", "DCSM Moulobibazar");

            Register("mirpur", "CSM, Mirpur",
                "CSM, Mirpur", "CSM, Mirpur Digitech", "DCSM Mirpur");

            Register("mohammadpur", "CSM, Mohammadpur",
                "CSM, Mohammadpur", "CSM, Mohammadpur Digitech", "DCSM Mohammadpur");

            Register("motijheel", "CSM, Motijheel (Cellular Phone)",
                "CSM, Motijheel (Cellular Phone)", "DCSM Motijheel");

            Register("munshiganj", "CSM, Munshiganj",
                "CSM, Munshiganj", "CSM, Munshiganj Digitech", "DCSM Munshiganj");

            Register("mymensingh", "CSM, Mymensingh",
                "CSM, Mymensingh", "CSM, Mymensingh Digitech", "DCSM Mymenshing");

            Register("naogaon", "CSM, Naogaon",
                "CSM, Naogaon", "CSM, Naogaon Digitech", "DCSM Naogaon");

            Register("narsingdi", "CSM, Narsingdi",
                "CSM, Narsingdi", "CSM, Narsingdi (Cellular Phone)", "CSM, Narsingdi Digitech", "DCSM Narsingdi");

            Register("natore", "CSM, Natore",
                "CSM, Natore", "CSM, Natore Digitech", "DCSM Natore");

            Register("netrokona", "CSM, Netrokona",
                "CSM, Netrokona", "CSM, Netrokona Digitech", "DCSM Netrokona");

            Register("nilphamari", "CSM, Nilphamari",
                "CSM, Nilphamari", "CSM, Nilphamari Digitech", "DCSM Nilphamari");

            Register("pabna", "CSM, Pabna",
                "CSM, Pabna", "CSM, Pabna Digitech", "DCSM Pabna");

            Register("patiya", "CSM, Patiya",
                "CSM, Patiya", "CSM, Patiya Digitech", "DCSM Patiya");

            Register("patuakhali", "CSM, Patuakhali",
                "CSM, Patuakhail Digitech", "CSM, Patuakhali", "CSM, Patuakhali Digitech", "DCSM Patuakhali");

            Register("pirojpur", "CSM, Pirojpur",
                "CSM, Pirojpur", "CSM, Pirojpur Digitech", "DCSM Pirojpur");

            Register("rajbari", "CSM, Rajbari",
                "CSM, Rajbari", "CSM, Rajbari Digitech", "DCSM Rajbari");

            Register("rajshahi", "CSM, Rajshahi",
                "CSM, Rajshahi", "CSM, Rajshahi Digitech", "DCSM Rajshahi");

            Register("rangpur", "CSM, Rangpur",
                "CSM, Rangpur", "CSM, Rangpur Digitech", "DCSM Rangpur");

            Register("satkhira", "CSM, Satkhira",
                "CSM, Sathkhira Digitech", "CSM, Satkhira", "CSM, Satkhira Digitech", "DCSM Satkhira");

            Register("shariatpur", "CSM, Shariatpur",
                "CSM, Shariatpur", "CSM, Shariatpur Digitech", "DCSM Shariatpur");

            Register("sherpur", "CSM, Sherpur",
                "CSM, Sherpur", "CSM, Sherpur Digitech", "DCSM Sherpur");

            Register("sirajgonj", "CSM, Sirajgonj",
                "CSM, Sirajgonj", "CSM, Sirajgonj Digitech", "DCSM Sirajgonj");

            Register("sunamganj", "CSM, Sunamgonj",
                "CSM, Sunamganj Digitech", "CSM, Sunamgonj", "CSM, Sunamgonj Digitech", "DCSM Sunamganj");

            Register("sylhet", "CSM, Sylhet (Cellular Phone)",
                "CSM, Sylhet (Cellular Phone)", "DCSM Sylhet");

            Register("tangail", "CSM, Tangail",
                "CSM, Tangail", "CSM, Tangail Digitech", "DCSM Tangail");

            Register("thakurgaon", "CSM, Thakurgaon",
                "CSM, Thakurgaon", "CSM, Thakurgaon Digitech", "DCSM Thakurgaon");

            Register("uttara", "CSM, Uttara",
                "CSM, Uttara", "CSM, Uttara Digitech", "DCSM Uttara");

            // Unmatched stock-side / repair-side centers
            Register("meherpurgangni", "DCSM Meherpur(Gangni)", "DCSM Meherpur(Gangni)");
            Register("savartouchpoint", "DCSM Savar Touch Point", "DCSM Savar Touch Point");
            Register("corporate", "Corporate DCSM", "Corporate DCSM");
            Register("barguna", "CSM, Barguna", "CSM, Barguna");
            Register("charfassion", "CSM, Charfassion", "CSM, Charfassion");
            Register("mongla", "CSM, Mongla", "CSM, Mongla");
            Register("muradnagar", "CSM, Muradnagar", "CSM, Muradnagar");
            Register("palashbari", "CSM, Palashbari", "CSM, Palashbari");
            Register("dakshinsurma", "Dakshin Surma Express Service Point", "Dakshin Surma Express Service Point");

            // Slug aliases for WCRM "<Name> Service Point" and spelling variants
            SlugAliases["centralservicepoint"] = "central";
            SlugAliases["central"] = "central";
            SlugAliases["corporate"] = "corporate";
            SlugAliases["mymenshing"] = "mymensingh";
            SlugAliases["moulobibazar"] = "maulvibazar";
            SlugAliases["moulvibazar"] = "maulvibazar";
            SlugAliases["comillah"] = "comilla";
            SlugAliases["cumilla"] = "comilla";
            SlugAliases["cumillatouchpoint"] = "comilla";
            SlugAliases["kushtia"] = "kustia";
            SlugAliases["kishoregonj"] = "kishorganj";
            SlugAliases["kishorgonj"] = "kishorganj";
            SlugAliases["habigonj"] = "habiganj";
            SlugAliases["manikgonj"] = "manikganj";
            SlugAliases["keraniganj"] = "keranigonj";
            SlugAliases["sunamgonj"] = "sunamganj";
            SlugAliases["sirajganj"] = "sirajgonj";
            SlugAliases["gopalganj"] = "gopalgonj";
            SlugAliases["munshigonj"] = "munshiganj";
            SlugAliases["chapainawabgonj"] = "chapainawabganj";
            SlugAliases["coxsbazar"] = "coxsbazar";
            SlugAliases["brahmanbaria"] = "bbaria";
            SlugAliases["chittagong"] = "agrabad";
            SlugAliases["chattogram"] = "agrabad";
            SlugAliases["ctgagrabad"] = "agrabad";
            SlugAliases["ctgoxygen"] = "ctgoxygen";
            SlugAliases["ctgoxyzen"] = "ctgoxygen";
            SlugAliases["oxygen"] = "ctgoxygen";
            SlugAliases["oxyzen"] = "ctgoxygen";
            SlugAliases["patuakhail"] = "patuakhali";
            SlugAliases["sathkhira"] = "satkhira";
            SlugAliases["bogura"] = "bogra";
            SlugAliases["jashore"] = "jessore";
            SlugAliases["barishal"] = "barisal";
            SlugAliases["narshingdi"] = "narsingdi";
            SlugAliases["lakshmipur"] = "laxmipur";
            SlugAliases["chowmuhani"] = "chowmohani";
            SlugAliases["khagrachhari"] = "khagrachari";
            SlugAliases["charfasson"] = "charfassion";
            SlugAliases["charfesson"] = "charfassion";
            SlugAliases["dakshinsurmaexpress"] = "dakshinsurma";
        }

        private static void Register(string canonicalKey, string displayName, params string[] variants)
        {
            CanonicalKeyToDisplay[canonicalKey] = displayName;
            for (int i = 0; i < variants.Length; i++)
            {
                string v = (variants[i] ?? "").Trim();
                if (!string.IsNullOrEmpty(v))
                {
                    ExactToCanonicalKey[v] = canonicalKey;
                }
            }
        }

        public static string CanonicalKey(string rawName)
        {
            string s = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(s))
            {
                return "";
            }

            string exact;
            if (ExactToCanonicalKey.TryGetValue(s, out exact))
            {
                return exact;
            }

            string work = Regex.Replace(s, @"\s+", " ").Trim();

            if (work.StartsWith("DCSM ", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(5).Trim();
            }
            else if (work.StartsWith("CSM,", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(4).Trim();
            }
            else if (work.StartsWith("CSM-", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(4).Trim();
            }
            else if (work.StartsWith("CSM ", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(4).Trim();
            }

            if (work.EndsWith(" Service Point", StringComparison.OrdinalIgnoreCase) &&
                !work.Equals("Central Service Point", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(0, work.Length - " Service Point".Length).Trim();
            }
            if (work.EndsWith(" (Cellular Phone)", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(0, work.Length - " (Cellular Phone)".Length).Trim();
            }
            if (work.EndsWith(" Digitech", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(0, work.Length - " Digitech".Length).Trim();
            }
            if (work.EndsWith(" Touch Point", StringComparison.OrdinalIgnoreCase) &&
                !work.Equals("Savar Touch Point", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(0, work.Length - " Touch Point".Length).Trim();
            }
            if (work.EndsWith(" DCSM", StringComparison.OrdinalIgnoreCase))
            {
                work = work.Substring(0, work.Length - " DCSM".Length).Trim();
            }

            StringBuilder sb = new StringBuilder(work.Length);
            for (int i = 0; i < work.Length; i++)
            {
                char ch = work[i];
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                }
            }

            string slug = sb.ToString();
            string alias;
            if (SlugAliases.TryGetValue(slug, out alias))
            {
                return alias;
            }
            return slug;
        }

        public static string DisplayName(string canonicalKey, string fallbackRaw)
        {
            if (!string.IsNullOrEmpty(canonicalKey))
            {
                string disp;
                if (CanonicalKeyToDisplay.TryGetValue(canonicalKey, out disp))
                {
                    return disp;
                }
            }
            return (fallbackRaw ?? "").Trim();
        }
    }

    #endregion

    #region WebsConfig & WebsApiClient

    internal static class WebsConfig
    {
        public const string BaseUrl = "https://erpservice.waltonbd.com/webs/1225/";
        public const string LoginPage = "index.php";
        public const string OnhandFormPage = "mob_spar_on_hand_sales_p.php?mid=154";
        public const string OnhandResultDefault = "mob_spar_on_hand_sales_result_p.php";
        public const string DetailsPathFormat = "spare_parts_details.php?item={0}";
        public const string CrmOnhandPathFormat = "spare_parts_crm_onhand.php?item={0}";
    }

    internal sealed class WebsAuthException : Exception
    {
        public WebsAuthException(string message) : base(message) { }
    }

    internal sealed class WebsStockEntry
    {
        public string RawOrganization { get; set; }
        public string CanonicalKey { get; set; }
        public string DisplayName { get; set; }
        public double OnhandQty { get; set; }
        public double WcrmOnhandQty { get; set; }
        public double NetQty { get; set; }
    }

    internal sealed class SpareStockResult
    {
        public string SpareCode { get; set; }
        public string ItemId { get; set; }
        public bool FoundInOnhand { get; set; }
        public List<WebsStockEntry> Entries { get; set; }
        public string ErrorMessage { get; set; }
    }

    internal sealed class WebsApiClient
    {
        private static readonly Regex TrBoundaryRegex = new Regex(@"<tr\b[^>]*>|</tr\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TableEndRegex = new Regex(@"</table\s*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ThRegex = new Regex(@"<th\b[^>]*>(.*?)(?=</th\s*>|<th\b|<td\b|<tr\b|</tr\s*>|</table\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex TdRegex = new Regex(@"<td\b[^>]*>(.*?)(?=</td\s*>|<td\b|<th\b|<tr\b|</tr\s*>|</table\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex TagRegex = new Regex(@"<[^>]+>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex DetailsHrefRegex = new Regex(@"spare_parts_details\.php\?item=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FormActionRegex = new Regex(@"<form\b[^>]*name\s*=\s*[""']?contactform[""']?[^>]*action\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex Op3ValueRegex = new Regex(@"id\s*=\s*[""']op3[""'][^>]*value\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex JsOp3ValueRegex = new Regex(@"op3[^;{}\r\n]*\.value\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FromDateValueRegex = new Regex(@"<input\b[^>]*(?:name|id)\s*=\s*[""']from[""'][^>]*value\s*=\s*[""'](\d{1,2})/(\d{1,2})/(\d{4})[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex FromDateValueRevRegex = new Regex(@"<input\b[^>]*value\s*=\s*[""'](\d{1,2})/(\d{1,2})/(\d{4})[""'][^>]*(?:name|id)\s*=\s*[""']from[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private CookieContainer cookies = new CookieContainer();
        private readonly object lockObj = new object();
        private Dictionary<string, string> cachedItemIdMap;
        private string cachedItemIdDate;

        public bool IsSignedIn { get; private set; }
        public string SignedInUser { get; private set; }

        public void SignOut()
        {
            lock (lockObj)
            {
                cookies = new CookieContainer();
                IsSignedIn = false;
                SignedInUser = null;
                cachedItemIdMap = null;
                cachedItemIdDate = null;
            }
        }

        public void InvalidateSummaryCache()
        {
            lock (lockObj)
            {
                cachedItemIdMap = null;
                cachedItemIdDate = null;
            }
        }

        public void Login(string employeeId, string hrmsPassword)
        {
            if (string.IsNullOrWhiteSpace(employeeId) || string.IsNullOrWhiteSpace(hrmsPassword))
            {
                throw new InvalidOperationException("Enter both WEBS Employee ID and HRMS Password.");
            }

            CookieContainer freshCookies = new CookieContainer();
            string emp = employeeId.Trim();

            GetText(WebsConfig.BaseUrl + WebsConfig.LoginPage, freshCookies, 25000);

            string postBody = "userName=" + Uri.EscapeDataString(emp) +
                              "&password=" + Uri.EscapeDataString(hrmsPassword) +
                              "&submit=";
            string respHtml = PostForm(WebsConfig.BaseUrl + WebsConfig.LoginPage, postBody, freshCookies, 25000);

            if (LooksLikeLoginPage(respHtml))
            {
                throw new WebsAuthException("WEBS sign-in failed. Check Employee ID and HRMS Password.");
            }

            lock (lockObj)
            {
                cookies = freshCookies;
                IsSignedIn = true;
                SignedInUser = emp;
                cachedItemIdMap = null;
                cachedItemIdDate = null;
            }
        }

        public static string FormatWebsDate(DateTime reportDate, string formHtml = null)
        {
            if (!string.IsNullOrEmpty(formHtml))
            {
                Match m = FromDateValueRegex.Match(formHtml);
                if (!m.Success)
                {
                    m = FromDateValueRevRegex.Match(formHtml);
                }
                if (m.Success)
                {
                    int p1;
                    int p2;
                    if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out p1) &&
                        int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out p2))
                    {
                        if (p1 > 12 && p2 <= 12)
                        {
                            return reportDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                        }
                        if (p2 > 12 && p1 <= 12)
                        {
                            return reportDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
                        }
                    }
                }
            }
            return reportDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
        }

        public Dictionary<string, string> FetchOnhandItemIdMap(DateTime reportDate, Action<string> progress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string cacheKey = reportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            lock (lockObj)
            {
                if (cachedItemIdMap != null && cachedItemIdMap.Count > 0 && string.Equals(cachedItemIdDate, cacheKey, StringComparison.Ordinal))
                {
                    return cachedItemIdMap;
                }
            }

            CookieContainer cc = GetCookiesSnapshot();
            if (progress != null)
            {
                progress("WEBS: Opening ONHAND form (" + cacheKey + ")...");
            }

            string formHtml = GetText(WebsConfig.BaseUrl + WebsConfig.OnhandFormPage, cc, 30000);
            if (LooksLikeLoginPage(formHtml))
            {
                throw new WebsAuthException("WEBS session expired. Please sign in again.");
            }

            string actionRel = WebsConfig.OnhandResultDefault;
            Match mAct = FormActionRegex.Match(formHtml);
            if (mAct.Success && !string.IsNullOrWhiteSpace(mAct.Groups[1].Value))
            {
                actionRel = mAct.Groups[1].Value.Trim();
            }

            string op3Val = "on";
            Match mJsOp3 = JsOp3ValueRegex.Match(formHtml);
            if (mJsOp3.Success && !string.IsNullOrWhiteSpace(mJsOp3.Groups[1].Value))
            {
                op3Val = mJsOp3.Groups[1].Value.Trim();
            }
            else
            {
                Match mAttrOp3 = Op3ValueRegex.Match(formHtml);
                if (mAttrOp3.Success && !string.IsNullOrWhiteSpace(mAttrOp3.Groups[1].Value))
                {
                    op3Val = mAttrOp3.Groups[1].Value.Trim();
                }
            }

            string dateStr = FormatWebsDate(reportDate, formHtml);

            ct.ThrowIfCancellationRequested();
            if (progress != null)
            {
                progress("WEBS: Loading ONHAND summary to map Spare Codes (" + dateStr + ")...");
            }

            string resultUrl = actionRel.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? actionRel
                : (WebsConfig.BaseUrl + actionRel.TrimStart('/'));

            string postBody = "from=" + Uri.EscapeDataString(dateStr) +
                              "&to=" + Uri.EscapeDataString(dateStr) +
                              "&operation=" + Uri.EscapeDataString(op3Val) +
                              "&Submit=Search";

            string resultHtml = PostForm(resultUrl, postBody, cc, 180000);
            if (LooksLikeLoginPage(resultHtml))
            {
                throw new WebsAuthException("WEBS session expired. Please sign in again.");
            }

            Dictionary<string, string> map = ParseOnhandSummaryItemIds(resultHtml);
            if (map.Count == 0 && reportDate.Day != reportDate.Month)
            {
                string mmdd = reportDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
                string ddmm = reportDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                string altDateStr = string.Equals(dateStr, mmdd, StringComparison.Ordinal) ? ddmm : mmdd;

                ct.ThrowIfCancellationRequested();
                if (progress != null)
                {
                    progress("WEBS: Retrying ONHAND summary (" + altDateStr + ")...");
                }

                string altPostBody = "from=" + Uri.EscapeDataString(altDateStr) +
                                     "&to=" + Uri.EscapeDataString(altDateStr) +
                                     "&operation=" + Uri.EscapeDataString(op3Val) +
                                     "&Submit=Search";
                string altResultHtml = PostForm(resultUrl, altPostBody, cc, 180000);
                if (LooksLikeLoginPage(altResultHtml))
                {
                    throw new WebsAuthException("WEBS session expired. Please sign in again.");
                }

                map = ParseOnhandSummaryItemIds(altResultHtml);
            }

            if (map.Count == 0)
            {
                throw new InvalidOperationException("WEBS ONHAND summary returned 0 spare items for " + dateStr + ". Check the WEBS date or try again.");
            }

            lock (lockObj)
            {
                cachedItemIdMap = map;
                cachedItemIdDate = cacheKey;
            }
            return map;
        }

        public SpareStockResult FetchSpareStock(string spareCode, string itemId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string cleanCode = (spareCode ?? "").Trim();

            SpareStockResult res = new SpareStockResult();
            res.SpareCode = cleanCode;
            res.ItemId = itemId;
            res.FoundInOnhand = !string.IsNullOrEmpty(itemId);
            res.Entries = new List<WebsStockEntry>();

            if (string.IsNullOrEmpty(cleanCode))
            {
                res.FoundInOnhand = false;
                return res;
            }

            if (string.IsNullOrEmpty(itemId))
            {
                return res;
            }

            CookieContainer cc = GetCookiesSnapshot();

            string onhandUrl = WebsConfig.BaseUrl + string.Format(CultureInfo.InvariantCulture, WebsConfig.DetailsPathFormat, Uri.EscapeDataString(itemId));
            string onhandHtml = GetText(onhandUrl, cc, 30000);
            if (LooksLikeLoginPage(onhandHtml))
            {
                throw new WebsAuthException("WEBS session expired. Please sign in again.");
            }

            ct.ThrowIfCancellationRequested();

            string wcrmUrl = WebsConfig.BaseUrl + string.Format(CultureInfo.InvariantCulture, WebsConfig.CrmOnhandPathFormat, Uri.EscapeDataString(cleanCode));
            string wcrmHtml = GetText(wcrmUrl, cc, 30000);
            if (LooksLikeLoginPage(wcrmHtml))
            {
                throw new WebsAuthException("WEBS session expired. Please sign in again.");
            }

            List<KeyValuePair<string, double>> onhandRows = ParseCsmStockTable(onhandHtml);
            List<KeyValuePair<string, double>> wcrmRows = ParseCsmStockTable(wcrmHtml);
            res.Entries = ComputeCsmNetStock(onhandRows, wcrmRows);
            return res;
        }

        public static Dictionary<string, string> ParseOnhandSummaryItemIds(string html)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(html))
            {
                return map;
            }

            int codeColIdx = 1;
            int headerColCount = 4;
            bool foundHeader = false;

            List<string> rows = ExtractTableRowHtmlChunks(html);
            for (int i = 0; i < rows.Count; i++)
            {
                string trContent = rows[i];
                if (!foundHeader)
                {
                    MatchCollection ths = ThRegex.Matches(trContent);
                    if (ths.Count >= 2)
                    {
                        headerColCount = ths.Count;
                        for (int h = 0; h < ths.Count; h++)
                        {
                            string headerText = StripHtml(ths[h].Groups[1].Value);
                            if (headerText.IndexOf("Item Code", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                string.Equals(headerText, "Code", StringComparison.OrdinalIgnoreCase))
                            {
                                codeColIdx = h;
                                break;
                            }
                        }
                        foundHeader = true;
                        continue;
                    }
                }

                MatchCollection tds = TdRegex.Matches(trContent);
                if (tds.Count == 0)
                {
                    continue;
                }

                int rowStride = (headerColCount >= 2 && tds.Count >= headerColCount * 2 && tds.Count % headerColCount == 0)
                    ? headerColCount
                    : tds.Count;

                for (int offset = 0; offset < tds.Count; offset += rowStride)
                {
                    int rowLen = Math.Min(rowStride, tds.Count - offset);
                    if (rowLen < 2)
                    {
                        continue;
                    }

                    Match hrefMatch = null;
                    for (int c = 0; c < rowLen; c++)
                    {
                        Match m = DetailsHrefRegex.Match(tds[offset + c].Groups[1].Value);
                        if (m.Success)
                        {
                            hrefMatch = m;
                            break;
                        }
                    }
                    if ((hrefMatch == null || !hrefMatch.Success) && rowStride == tds.Count)
                    {
                        hrefMatch = DetailsHrefRegex.Match(trContent);
                    }
                    if (hrefMatch == null || !hrefMatch.Success)
                    {
                        continue;
                    }

                    string itemId = hrefMatch.Groups[1].Value;
                    string code = "";
                    if (codeColIdx >= 0 && codeColIdx < rowLen)
                    {
                        code = StripHtml(tds[offset + codeColIdx].Groups[1].Value);
                    }
                    if (string.IsNullOrEmpty(code) && rowLen > 1)
                    {
                        code = StripHtml(tds[offset + 1].Groups[1].Value);
                    }

                    if (!string.IsNullOrEmpty(code))
                    {
                        map[code.Trim().ToUpperInvariant()] = itemId;
                    }
                }
            }

            return map;
        }

        public static List<KeyValuePair<string, double>> ParseCsmStockTable(string html)
        {
            List<KeyValuePair<string, double>> rows = new List<KeyValuePair<string, double>>();
            if (string.IsNullOrEmpty(html))
            {
                return rows;
            }

            int orgColIdx = 1;
            int qtyColIdx = 4;
            int headerColCount = 5;
            bool foundHeader = false;
            bool hasTh = html.IndexOf("<th", StringComparison.OrdinalIgnoreCase) >= 0;

            List<string> trChunks = ExtractTableRowHtmlChunks(html);
            for (int i = 0; i < trChunks.Count; i++)
            {
                string trContent = trChunks[i];

                if (!foundHeader)
                {
                    MatchCollection ths = ThRegex.Matches(trContent);
                    if (ths.Count >= 2)
                    {
                        headerColCount = ths.Count;
                        for (int h = 0; h < ths.Count; h++)
                        {
                            string hText = StripHtml(ths[h].Groups[1].Value);
                            if (hText.IndexOf("Organization", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                orgColIdx = h;
                            }
                            else if (hText.IndexOf("Onhand", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     hText.IndexOf("Qty", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                qtyColIdx = h;
                            }
                        }
                        foundHeader = true;
                        continue;
                    }
                    if (hasTh)
                    {
                        continue;
                    }
                }

                MatchCollection tds = TdRegex.Matches(trContent);
                if (tds.Count < 2)
                {
                    continue;
                }

                int rowStride = (headerColCount >= 2 && tds.Count >= headerColCount * 2 && tds.Count % headerColCount == 0)
                    ? headerColCount
                    : tds.Count;

                for (int offset = 0; offset < tds.Count; offset += rowStride)
                {
                    int rowLen = Math.Min(rowStride, tds.Count - offset);
                    if (rowLen < 2)
                    {
                        continue;
                    }

                    string firstCell = StripHtml(tds[offset].Groups[1].Value);
                    if (string.Equals(firstCell, "SL No", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(firstCell, "SL", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(firstCell, "Total", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string org = (orgColIdx >= 0 && orgColIdx < rowLen) ? StripHtml(tds[offset + orgColIdx].Groups[1].Value) : "";
                    if (string.IsNullOrWhiteSpace(org) || string.Equals(org, "Total", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int qIdx = (qtyColIdx >= 0 && qtyColIdx < rowLen) ? qtyColIdx : (rowLen - 1);
                    string qtyStr = StripHtml(tds[offset + qIdx].Groups[1].Value);
                    double? qty = InterTransferProcessor.ParseNum(qtyStr);
                    if (!qty.HasValue)
                    {
                        continue;
                    }

                    rows.Add(new KeyValuePair<string, double>(org, qty.Value));
                }
            }

            return rows;
        }

        public static List<WebsStockEntry> ComputeCsmNetStock(
            List<KeyValuePair<string, double>> onhandRows,
            List<KeyValuePair<string, double>> wcrmRows)
        {
            Dictionary<string, double> onhandByKey = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> rawOrgByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, double> wcrmByKey = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            if (onhandRows != null)
            {
                for (int i = 0; i < onhandRows.Count; i++)
                {
                    string rawOrg = (onhandRows[i].Key ?? "").Trim();
                    string key = CsmNameNormalizer.CanonicalKey(rawOrg);
                    if (string.IsNullOrEmpty(key)) continue;

                    double prev;
                    onhandByKey.TryGetValue(key, out prev);
                    onhandByKey[key] = prev + onhandRows[i].Value;

                    if (!rawOrgByKey.ContainsKey(key))
                    {
                        rawOrgByKey[key] = rawOrg;
                    }
                }
            }

            if (wcrmRows != null)
            {
                for (int i = 0; i < wcrmRows.Count; i++)
                {
                    string rawOrg = (wcrmRows[i].Key ?? "").Trim();
                    string key = CsmNameNormalizer.CanonicalKey(rawOrg);
                    if (string.IsNullOrEmpty(key)) continue;

                    double prev;
                    wcrmByKey.TryGetValue(key, out prev);
                    wcrmByKey[key] = prev + wcrmRows[i].Value;
                }
            }

            List<WebsStockEntry> entries = new List<WebsStockEntry>();
            foreach (KeyValuePair<string, double> kv in onhandByKey)
            {
                string key = kv.Key;
                double onhandQty = kv.Value;
                double wcrmQty;
                wcrmByKey.TryGetValue(key, out wcrmQty);
                double netQty = onhandQty - wcrmQty;

                if (netQty >= 1.0)
                {
                    WebsStockEntry entry = new WebsStockEntry();
                    entry.RawOrganization = rawOrgByKey[key];
                    entry.CanonicalKey = key;
                    entry.DisplayName = CsmNameNormalizer.DisplayName(key, entry.RawOrganization);
                    entry.OnhandQty = onhandQty;
                    entry.WcrmOnhandQty = wcrmQty;
                    entry.NetQty = netQty;
                    entries.Add(entry);
                }
            }

            entries.Sort(delegate(WebsStockEntry a, WebsStockEntry b)
            {
                int cmp = b.NetQty.CompareTo(a.NetQty);
                if (cmp != 0) return cmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            return entries;
        }

        private CookieContainer GetCookiesSnapshot()
        {
            lock (lockObj)
            {
                return cookies;
            }
        }

        private static bool LooksLikeLoginPage(string html)
        {
            if (string.IsNullOrEmpty(html)) return false;
            return html.IndexOf("name=\"userName\"", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   html.IndexOf("name='userName'", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   html.IndexOf("Enter Login Details", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static List<string> ExtractTableRowHtmlChunks(string html)
        {
            List<string> chunks = new List<string>();
            if (string.IsNullOrEmpty(html))
            {
                return chunks;
            }

            string[] parts = TrBoundaryRegex.Split(html);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (string.IsNullOrWhiteSpace(part))
                {
                    continue;
                }
                Match endTable = TableEndRegex.Match(part);
                if (endTable.Success)
                {
                    part = part.Substring(0, endTable.Index);
                }
                if (part.IndexOf("<td", StringComparison.OrdinalIgnoreCase) < 0 &&
                    part.IndexOf("<th", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                chunks.Add(part);
            }
            return chunks;
        }

        private static string StripHtml(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string withoutTags = TagRegex.Replace(raw, " ");
            string decoded = WebUtility.HtmlDecode(withoutTags);
            return Regex.Replace(decoded, @"\s+", " ").Trim();
        }

        private static string GetText(string url, CookieContainer cc, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.CookieContainer = cc;
            req.UserAgent = "Mozilla/5.0";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream stream = resp.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        private static string PostForm(string url, string formBody, CookieContainer cc, int timeoutMs)
        {
            byte[] data = Encoding.UTF8.GetBytes(formBody);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/x-www-form-urlencoded";
            req.CookieContainer = cc;
            req.UserAgent = "Mozilla/5.0";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;
            req.ContentLength = data.Length;

            using (Stream reqStream = req.GetRequestStream())
            {
                reqStream.Write(data, 0, data.Length);
            }

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream stream = resp.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }
    }

    #endregion

    #region InterTransferRow & InterTransferProcessor

    internal sealed class InterTransferRow
    {
        public int SL { get; set; }
        public string MatchType { get; set; }
        public string ServiceCenter { get; set; }
        public string ServiceNo { get; set; }
        public string CustomerName { get; set; }
        public string PartsName { get; set; }
        public string SpareCode { get; set; }
        public int? SrDuration { get; set; }
        public int? PpDuration { get; set; }
        public double? Cs { get; set; }
        public double? Rm { get; set; }
        public double? Ns { get; set; }
        public double? SafetyStock { get; set; }
        public string Instruction { get; set; }
        public string AvailableCsms { get; set; }
        public List<WebsStockEntry> AvailableEntries { get; set; }
        public Dictionary<string, object> RawData { get; set; }
    }

    internal static class InterTransferProcessor
    {
        public const string WaitingLabel = "Waiting for Excellence Feedback";
        public const string PrimaryInterLabel = "Inter-transfer";
        public const string CanBeInterLabel = "Can be Inter-transfer";
        public const double NsMin = 5.0;

        public static readonly HashSet<string> P1Routed = new HashSet<string>(StringComparer.Ordinal)
        {
            "Alternative Solution",
            "Take From Safety Stock",
            "Taking From Safety Stock",
            "Take from RM",
            "Taking from RM"
        };

        public static string Clean(object value)
        {
            if (value == null)
            {
                return "";
            }
            return Convert.ToString(value, CultureInfo.InvariantCulture).Trim();
        }

        public static string NormalizeInstruction(object raw)
        {
            string instr = Clean(raw);
            if (instr == "Waiting for SE Feedback" || instr == "Waiting Feedback")
            {
                return WaitingLabel;
            }
            return instr;
        }

        public static double? ParseNum(object raw)
        {
            if (raw == null || raw is bool)
            {
                return null;
            }
            if (raw is int || raw is long || raw is float || raw is double || raw is decimal)
            {
                double dv = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                if (double.IsNaN(dv) || double.IsInfinity(dv))
                {
                    return null;
                }
                return dv;
            }
            string s = Clean(raw);
            if (string.IsNullOrEmpty(s))
            {
                return null;
            }
            double parsed;
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out parsed))
            {
                if (!double.IsNaN(parsed) && !double.IsInfinity(parsed))
                {
                    return parsed;
                }
            }
            return null;
        }

        public static bool NsUsable(object rawNs)
        {
            double? n = ParseNum(rawNs);
            return n.HasValue && n.Value > NsMin;
        }

        public static int? DurationNum(object raw)
        {
            double? n = ParseNum(raw);
            if (!n.HasValue || n.Value < 0)
            {
                return null;
            }
            return (int)Math.Round(n.Value, MidpointRounding.AwayFromZero);
        }

        public static bool TryParseDate(object raw, out DateTime result)
        {
            result = DateTime.MinValue;
            if (raw == null)
            {
                return false;
            }

            if (raw is DateTime)
            {
                result = ((DateTime)raw).Date;
                return true;
            }

            Dictionary<string, object> dict = raw as Dictionary<string, object>;
            if (dict != null && dict.ContainsKey("__date"))
            {
                return TryParseDate(dict["__date"], out result);
            }

            string s = Clean(raw);
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }

            string[] exactFormats = new string[]
            {
                "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "dd.MM.yyyy", "d.M.yyyy",
                "dd/MM/yy", "dd-MM-yy", "dd.MM.yy",
                "yyyy-MM-dd", "yyyy/MM/dd"
            };

            DateTime dt;
            if (DateTime.TryParseExact(s, exactFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            {
                result = dt.Date;
                return true;
            }

            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt))
            {
                result = dt.ToLocalTime().Date;
                return true;
            }

            if (DateTime.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.None, out dt))
            {
                result = dt.Date;
                return true;
            }

            return false;
        }

        public static DateTime P1RefDate(Dictionary<string, object> row, DateTime? lastCalcRefDate)
        {
            if (row != null)
            {
                DateTime rcv;
                object rcvObj;
                if (row.TryGetValue("Receive Date", out rcvObj) && TryParseDate(rcvObj, out rcv))
                {
                    object srRaw = GetFirstValue(row, "SR Duration", "Parts Pending Duration (Days)");
                    int? srDays = DurationNum(srRaw);
                    if (srDays.HasValue)
                    {
                        return rcv.Date.AddDays(srDays.Value);
                    }
                }
            }

            if (lastCalcRefDate.HasValue)
            {
                return lastCalcRefDate.Value.Date;
            }

            return DateTime.Today;
        }

        public static int? P1SrDuration(Dictionary<string, object> row, DateTime? lastCalcRefDate)
        {
            if (row == null)
            {
                return null;
            }

            int? direct = DurationNum(GetFirstValue(row, "SR Duration", "Parts Pending Duration (Days)"));
            if (direct.HasValue)
            {
                return direct.Value;
            }

            DateTime rcv;
            object rcvObj;
            if (row.TryGetValue("Receive Date", out rcvObj) && TryParseDate(rcvObj, out rcv))
            {
                DateTime end = P1RefDate(row, lastCalcRefDate);
                int days = (int)Math.Floor((end.Date - rcv.Date).TotalDays);
                return days >= 0 ? (int?)days : 0;
            }

            return null;
        }

        public static int? P1PpDuration(Dictionary<string, object> row, DateTime? lastCalcRefDate)
        {
            if (row == null)
            {
                return null;
            }

            int? direct = DurationNum(GetValue(row, "PP Duration"));
            if (direct.HasValue)
            {
                return direct.Value;
            }

            DateTime ppDate;
            object ppObj;
            if (row.TryGetValue("Parts Pending Date", out ppObj) && TryParseDate(ppObj, out ppDate))
            {
                DateTime end = P1RefDate(row, lastCalcRefDate);
                int days = (int)Math.Floor((end.Date - ppDate.Date).TotalDays);
                return days >= 0 ? (int?)days : 0;
            }

            return DurationNum(GetValue(row, "Parts Pending Duration (Days)"));
        }

        public static double? CsDisplay(Dictionary<string, object> row, string normalizedInstruction)
        {
            if (string.Equals(normalizedInstruction, WaitingLabel, StringComparison.Ordinal))
            {
                return 0;
            }
            return ParseNum(GetFirstValue(row, "CS Stock Total", "CS Available"));
        }

        public static List<InterTransferRow> ExtractInterTransferRows(
            List<Dictionary<string, object>> p1Output,
            DateTime? lastCalcRefDate,
            bool includeInterTransfer,
            bool includeCanBeInterTransfer)
        {
            List<InterTransferRow> output = new List<InterTransferRow>();
            if (p1Output == null || (!includeInterTransfer && !includeCanBeInterTransfer))
            {
                return output;
            }

            int sl = 0;
            for (int i = 0; i < p1Output.Count; i++)
            {
                Dictionary<string, object> r = p1Output[i];
                if (r == null)
                {
                    continue;
                }

                string instr = NormalizeInstruction(GetValue(r, "Instruction"));
                bool isPrimaryInter = string.Equals(instr, PrimaryInterLabel, StringComparison.Ordinal);
                bool isCanBeInter = !isPrimaryInter && P1Routed.Contains(instr) && NsUsable(GetValue(r, "NS Available"));

                if (!((includeInterTransfer && isPrimaryInter) || (includeCanBeInterTransfer && isCanBeInter)))
                {
                    continue;
                }

                sl++;
                InterTransferRow item = new InterTransferRow();
                item.SL = sl;
                item.MatchType = isPrimaryInter ? PrimaryInterLabel : CanBeInterLabel;
                item.ServiceCenter = Clean(GetValue(r, "Service Center"));
                item.ServiceNo = Clean(GetValue(r, "Service No"));
                item.CustomerName = Clean(GetValue(r, "Customer Name"));
                item.PartsName = Clean(GetValue(r, "Parts Name"));
                item.SpareCode = Clean(GetValue(r, "Spare Code"));
                item.SrDuration = P1SrDuration(r, lastCalcRefDate);
                item.PpDuration = P1PpDuration(r, lastCalcRefDate);
                item.Cs = CsDisplay(r, instr);
                item.Rm = ParseNum(GetValue(r, "RM Available"));
                item.Ns = ParseNum(GetValue(r, "NS Available"));
                item.SafetyStock = ParseNum(GetValue(r, "Safety Stock"));
                item.Instruction = isPrimaryInter ? PrimaryInterLabel : (instr + ", " + CanBeInterLabel);
                item.RawData = r;
                output.Add(item);
            }

            return output;
        }

        public static string FormatAvailableCsms(
            SpareStockResult stock,
            string requestingServiceCenter,
            out List<WebsStockEntry> filteredEntries)
        {
            return FormatAvailableCsms(stock, requestingServiceCenter, 1, 0, out filteredEntries);
        }

        public static string FormatAvailableCsms(
            SpareStockResult stock,
            string requestingServiceCenter,
            int minNetQty,
            int maxCsms,
            out List<WebsStockEntry> filteredEntries)
        {
            if (stock == null)
            {
                filteredEntries = null;
                return "";
            }

            if (!string.IsNullOrEmpty(stock.ErrorMessage))
            {
                filteredEntries = null;
                return "Error: " + stock.ErrorMessage;
            }

            if (!stock.FoundInOnhand)
            {
                filteredEntries = new List<WebsStockEntry>();
                return "Not in ONHAND";
            }

            int effectiveMin = minNetQty < 1 ? 1 : minNetQty;
            string reqKey = CsmNameNormalizer.CanonicalKey(requestingServiceCenter);
            List<WebsStockEntry> list = new List<WebsStockEntry>();

            if (stock.Entries != null)
            {
                for (int i = 0; i < stock.Entries.Count; i++)
                {
                    WebsStockEntry e = stock.Entries[i];
                    if (e == null || e.NetQty < effectiveMin)
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(reqKey) && string.Equals(e.CanonicalKey, reqKey, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    list.Add(e);
                }
            }

            list.Sort(delegate(WebsStockEntry a, WebsStockEntry b)
            {
                int cmp = b.NetQty.CompareTo(a.NetQty);
                if (cmp != 0) return cmp;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });

            if (maxCsms > 0 && list.Count > maxCsms)
            {
                list = list.GetRange(0, maxCsms);
            }

            filteredEntries = list;
            if (list.Count == 0)
            {
                return "None (0)";
            }

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < list.Count; i++)
            {
                if (i > 0) sb.Append("; ");
                sb.Append(list[i].DisplayName);
                sb.Append(" (");
                sb.Append(FormatDouble(list[i].NetQty));
                sb.Append(')');
            }
            return sb.ToString();
        }

        public static string EscapeCsv(string field)
        {
            if (field == null)
            {
                return "";
            }
            bool mustQuote = field.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) >= 0;
            if (!mustQuote)
            {
                return field;
            }
            return "\"" + field.Replace("\"", "\"\"") + "\"";
        }

        public static string BuildCsv(List<InterTransferRow> rows)
        {
            StringBuilder sb = new StringBuilder();
            string[] headers = new string[]
            {
                "SL", "Match Type", "Service Center", "Service No", "Customer Name",
                "Parts Name", "Spare Code", "SR Duration", "PP Duration",
                "CS", "RM", "NS", "S.Stock", "Instruction", "Available CSMs"
            };

            for (int i = 0; i < headers.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(EscapeCsv(headers[i]));
            }
            sb.AppendLine();

            if (rows != null)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    InterTransferRow r = rows[i];
                    string[] vals = new string[]
                    {
                        r.SL.ToString(CultureInfo.InvariantCulture),
                        r.MatchType,
                        r.ServiceCenter,
                        r.ServiceNo,
                        r.CustomerName,
                        r.PartsName,
                        r.SpareCode,
                        r.SrDuration.HasValue ? r.SrDuration.Value.ToString(CultureInfo.InvariantCulture) : "",
                        r.PpDuration.HasValue ? r.PpDuration.Value.ToString(CultureInfo.InvariantCulture) : "",
                        FormatDouble(r.Cs),
                        FormatDouble(r.Rm),
                        FormatDouble(r.Ns),
                        FormatDouble(r.SafetyStock),
                        r.Instruction,
                        r.AvailableCsms ?? ""
                    };

                    for (int c = 0; c < vals.Length; c++)
                    {
                        if (c > 0) sb.Append(',');
                        sb.Append(EscapeCsv(vals[c]));
                    }
                    sb.AppendLine();
                }
            }

            return sb.ToString();
        }

        public static string BuildTsv(List<InterTransferRow> rows)
        {
            StringBuilder sb = new StringBuilder();
            string[] headers = new string[]
            {
                "SL", "Match Type", "Service Center", "Service No", "Customer Name",
                "Parts Name", "Spare Code", "SR Duration", "PP Duration",
                "CS", "RM", "NS", "S.Stock", "Instruction", "Available CSMs"
            };
            sb.AppendLine(string.Join("\t", headers));

            if (rows != null)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    InterTransferRow r = rows[i];
                    string[] vals = new string[]
                    {
                        r.SL.ToString(CultureInfo.InvariantCulture),
                        CleanTab(r.MatchType),
                        CleanTab(r.ServiceCenter),
                        CleanTab(r.ServiceNo),
                        CleanTab(r.CustomerName),
                        CleanTab(r.PartsName),
                        CleanTab(r.SpareCode),
                        r.SrDuration.HasValue ? r.SrDuration.Value.ToString(CultureInfo.InvariantCulture) : "",
                        r.PpDuration.HasValue ? r.PpDuration.Value.ToString(CultureInfo.InvariantCulture) : "",
                        FormatDouble(r.Cs),
                        FormatDouble(r.Rm),
                        FormatDouble(r.Ns),
                        FormatDouble(r.SafetyStock),
                        CleanTab(r.Instruction),
                        CleanTab(r.AvailableCsms ?? "")
                    };
                    sb.AppendLine(string.Join("\t", vals));
                }
            }

            return sb.ToString();
        }

        private static string CleanTab(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string FormatDouble(double? d)
        {
            if (!d.HasValue) return "";
            return d.Value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static object GetValue(Dictionary<string, object> row, string key)
        {
            object val;
            if (row != null && row.TryGetValue(key, out val))
            {
                return val;
            }
            return null;
        }

        private static object GetFirstValue(Dictionary<string, object> row, string key1, string key2)
        {
            if (row == null) return null;
            object v1;
            if (row.TryGetValue(key1, out v1) && v1 != null && !string.IsNullOrWhiteSpace(Convert.ToString(v1, CultureInfo.InvariantCulture)))
            {
                return v1;
            }
            object v2;
            if (row.TryGetValue(key2, out v2))
            {
                return v2;
            }
            return null;
        }
    }

    #endregion

    #region Step3StoreCheck

    internal sealed class StoreOfficerContact
    {
        public string CanonicalKey { get; set; }
        public string RawCsmName { get; set; }
        public string OfficerName { get; set; }
        public string Phone { get; set; }
        public string WaPhone { get; set; }
    }

    internal sealed class Step3PartItem
    {
        public string SpareCode { get; set; }
        public string PartsName { get; set; }
        public int NetQty { get; set; }
        public bool Selected { get; set; }
        public string RowStatus { get; set; }
        public string PhysicalAvailQty { get; set; }
        public Dictionary<string, int> DestCounts { get; set; }
        public List<Step3CapturedReply> CapturedReplies { get; set; }
        public List<string> Requests { get; set; }
    }

    internal sealed class Step3CapturedReply
    {
        public DateTime Timestamp { get; set; }
        public bool HasTimestamp { get; set; }
        public string TimestampText { get; set; }
        public string Sender { get; set; }
        public bool Incoming { get; set; }
        public string Text { get; set; }
        public string DedupKey { get; set; }
    }

    internal sealed class CsmPhysicalCheckGroup
    {
        public string RecipientKey { get; set; }
        public string CanonicalKey { get; set; }
        public string CsmDisplay { get; set; }
        public string OfficerName { get; set; }
        public string Phone { get; set; }
        public string WaPhone { get; set; }
        public bool Selected { get; set; }
        public string SendStatus { get; set; }
        public string ReplyStatus { get; set; }
        public string Message { get; set; }
        public DateTime? SentAt { get; set; }
        public List<Step3CapturedReply> CapturedReplies { get; set; }
        public List<Step3PartItem> Parts { get; set; }
    }

    internal static class StoreOfficerDirectory
    {
        public static string NormalizePhoneForWhatsApp(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < raw.Length; i++)
            {
                if (char.IsDigit(raw[i])) sb.Append(raw[i]);
            }
            string digits = sb.ToString();
            if (digits.Length == 0) return "";
            if (digits.Length == 11 && digits.StartsWith("01", StringComparison.Ordinal))
            {
                return "+880" + digits.Substring(1);
            }
            if (digits.Length == 10 && digits.StartsWith("1", StringComparison.Ordinal))
            {
                return "+880" + digits;
            }
            if (digits.StartsWith("880", StringComparison.Ordinal))
            {
                return "+" + digits;
            }
            return "+880" + digits;
        }

        public static string ResolveContactKey(string rawCsm)
        {
            string trimmed = (rawCsm ?? "").Trim();
            if (trimmed.Length == 0) return "";

            if (string.Equals(trimmed, "Barishal", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = "CSM, Barisal";
            }
            else if (string.Equals(trimmed, "Dakshin Surma", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = "Dakshin Surma Express Service Point";
            }
            else if (string.Equals(trimmed, "Sirajganj", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = "CSM, Sirajgonj";
            }

            bool wantCellular = trimmed.IndexOf("Cellular Phone", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!wantCellular &&
                (string.Equals(trimmed, "Gazipur", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(trimmed, "Sylhet", StringComparison.OrdinalIgnoreCase)))
            {
                return "";
            }
            string key = CsmNameNormalizer.CanonicalKey(trimmed);
            if (string.IsNullOrEmpty(key) &&
                !trimmed.StartsWith("CSM", StringComparison.OrdinalIgnoreCase) &&
                !trimmed.StartsWith("DCSM", StringComparison.OrdinalIgnoreCase))
            {
                key = CsmNameNormalizer.CanonicalKey("CSM, " + trimmed);
            }
            return key ?? "";
        }

        public static void ParseFileBytes(string fileName, byte[] data, out List<string> headers, out List<Dictionary<string, string>> rows)
        {
            headers = new List<string>();
            rows = new List<Dictionary<string, string>>();
            if (data == null || data.Length == 0) return;

            string ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
            if (ext == ".xlsx")
            {
                ParseXlsxBytes(data, headers, rows);
            }
            else
            {
                char sep = ext == ".tsv" ? '\t' : ',';
                ParseDelimitedBytes(data, sep, headers, rows);
            }
        }

        private static void ParseDelimitedBytes(byte[] data, char sep, List<string> headers, List<Dictionary<string, string>> rows)
        {
            string text = Encoding.UTF8.GetString(data);
            List<List<string>> parsed = new List<List<string>>();
            List<string> currentRow = new List<string>();
            StringBuilder cell = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (inQuotes)
                {
                    if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else if (ch == '"')
                    {
                        inQuotes = false;
                    }
                    else
                    {
                        cell.Append(ch);
                    }
                }
                else
                {
                    if (ch == '"')
                    {
                        inQuotes = true;
                    }
                    else if (ch == sep)
                    {
                        currentRow.Add(cell.ToString());
                        cell.Length = 0;
                    }
                    else if (ch == '\r' || ch == '\n')
                    {
                        if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                        currentRow.Add(cell.ToString());
                        cell.Length = 0;
                        if (currentRow.Count > 1 || (currentRow.Count == 1 && currentRow[0].Length > 0))
                        {
                            parsed.Add(currentRow);
                        }
                        currentRow = new List<string>();
                    }
                    else
                    {
                        cell.Append(ch);
                    }
                }
            }
            if (cell.Length > 0 || currentRow.Count > 0)
            {
                currentRow.Add(cell.ToString());
                parsed.Add(currentRow);
            }
            if (parsed.Count == 0) return;

            for (int c = 0; c < parsed[0].Count; c++)
            {
                string h = (parsed[0][c] ?? "").Trim();
                headers.Add(h.Length == 0 ? "Column" + (c + 1) : h);
            }
            for (int r = 1; r < parsed.Count; r++)
            {
                Dictionary<string, string> dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int c = 0; c < headers.Count && c < parsed[r].Count; c++)
                {
                    dict[headers[c]] = (parsed[r][c] ?? "").Trim();
                }
                rows.Add(dict);
            }
        }

        private static void ParseXlsxBytes(byte[] data, List<string> headers, List<Dictionary<string, string>> rows)
        {
            using (MemoryStream ms = new MemoryStream(data))
            using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                List<string> sharedStrings = new List<string>();
                ZipArchiveEntry ssEntry = zip.GetEntry("xl/sharedStrings.xml");
                if (ssEntry != null)
                {
                    using (Stream s = ssEntry.Open())
                    {
                        XmlDocument ssDoc = new XmlDocument();
                        ssDoc.Load(s);
                        XmlNodeList sis = ssDoc.GetElementsByTagName("si");
                        for (int i = 0; i < sis.Count; i++)
                        {
                            StringBuilder sb = new StringBuilder();
                            XmlNodeList ts = ((XmlElement)sis[i]).GetElementsByTagName("t");
                            for (int j = 0; j < ts.Count; j++) sb.Append(ts[j].InnerText);
                            sharedStrings.Add(sb.ToString());
                        }
                    }
                }

                ZipArchiveEntry sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml");
                if (sheetEntry == null)
                {
                    foreach (ZipArchiveEntry e in zip.Entries)
                    {
                        if (e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                        {
                            sheetEntry = e;
                            break;
                        }
                    }
                }
                if (sheetEntry == null) return;

                List<Dictionary<int, string>> parsedRows = new List<Dictionary<int, string>>();
                int maxCol = 0;
                using (Stream s = sheetEntry.Open())
                {
                    XmlDocument shDoc = new XmlDocument();
                    shDoc.Load(s);
                    XmlNodeList rowNodes = shDoc.GetElementsByTagName("row");
                    for (int r = 0; r < rowNodes.Count; r++)
                    {
                        Dictionary<int, string> rowDict = new Dictionary<int, string>();
                        int nextCol = 0;
                        XmlNodeList cells = ((XmlElement)rowNodes[r]).GetElementsByTagName("c");
                        for (int c = 0; c < cells.Count; c++)
                        {
                            XmlElement cellEl = (XmlElement)cells[c];
                            string cellRef = cellEl.GetAttribute("r");
                            int colIdx = string.IsNullOrEmpty(cellRef) ? nextCol : ColumnIndexFromRef(cellRef);
                            nextCol = colIdx + 1;
                            if (colIdx > maxCol) maxCol = colIdx;

                            string cellType = cellEl.GetAttribute("t");
                            string val = "";
                            if (cellType == "s")
                            {
                                XmlNodeList vs = cellEl.GetElementsByTagName("v");
                                int idx;
                                if (vs.Count > 0 && int.TryParse(vs[0].InnerText, out idx) && idx >= 0 && idx < sharedStrings.Count)
                                {
                                    val = sharedStrings[idx];
                                }
                            }
                            else if (cellType == "inlineStr")
                            {
                                XmlNodeList ts = cellEl.GetElementsByTagName("t");
                                StringBuilder sb = new StringBuilder();
                                for (int j = 0; j < ts.Count; j++) sb.Append(ts[j].InnerText);
                                val = sb.ToString();
                            }
                            else
                            {
                                XmlNodeList vs = cellEl.GetElementsByTagName("v");
                                if (vs.Count > 0) val = vs[0].InnerText;
                            }
                            rowDict[colIdx] = (val ?? "").Trim();
                        }
                        if (rowDict.Count > 0) parsedRows.Add(rowDict);
                    }
                }

                if (parsedRows.Count == 0) return;
                Dictionary<int, string> headerRow = parsedRows[0];
                for (int c = 0; c <= maxCol; c++)
                {
                    string h;
                    headerRow.TryGetValue(c, out h);
                    h = (h ?? "").Trim();
                    headers.Add(h.Length == 0 ? "Column" + (c + 1) : h);
                }
                for (int r = 1; r < parsedRows.Count; r++)
                {
                    Dictionary<string, string> dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<int, string> kv in parsedRows[r])
                    {
                        if (kv.Key >= 0 && kv.Key < headers.Count) dict[headers[kv.Key]] = kv.Value;
                    }
                    rows.Add(dict);
                }
            }
        }

        private static int ColumnIndexFromRef(string cellRef)
        {
            int col = 0;
            for (int i = 0; i < cellRef.Length; i++)
            {
                char ch = cellRef[i];
                if (ch >= 'A' && ch <= 'Z') col = col * 26 + (ch - 'A' + 1);
                else if (ch >= 'a' && ch <= 'z') col = col * 26 + (ch - 'a' + 1);
                else break;
            }
            return col - 1;
        }

        public static string DetectColumn(List<string> headers, string[] keywords, int fallbackIdx)
        {
            if (headers == null || headers.Count == 0) return "";
            for (int k = 0; k < keywords.Length; k++)
            {
                for (int i = 0; i < headers.Count; i++)
                {
                    if (headers[i].IndexOf(keywords[k], StringComparison.OrdinalIgnoreCase) >= 0) return headers[i];
                }
            }
            return fallbackIdx >= 0 && fallbackIdx < headers.Count ? headers[fallbackIdx] : headers[0];
        }

        public static Dictionary<string, List<StoreOfficerContact>> BuildContactMap(
            List<string> headers, List<Dictionary<string, string>> rawRows, string csmCol, string nameCol, string phoneCol)
        {
            Dictionary<string, List<StoreOfficerContact>> map = new Dictionary<string, List<StoreOfficerContact>>(StringComparer.OrdinalIgnoreCase);
            if (rawRows == null) return map;

            string adjCol = "";
            if (headers != null && !string.IsNullOrEmpty(phoneCol))
            {
                int pIdx = headers.IndexOf(phoneCol);
                if (pIdx >= 0 && pIdx + 1 < headers.Count) adjCol = headers[pIdx + 1];
            }

            Dictionary<string, List<KeyValuePair<StoreOfficerContact, bool>>> rawByCsm =
                new Dictionary<string, List<KeyValuePair<StoreOfficerContact, bool>>>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < rawRows.Count; i++)
            {
                Dictionary<string, string> r = rawRows[i];
                string rawCsm = (!string.IsNullOrEmpty(csmCol) && r.ContainsKey(csmCol)) ? r[csmCol] : "";
                string name = (!string.IsNullOrEmpty(nameCol) && r.ContainsKey(nameCol)) ? r[nameCol] : "";
                string phone = (!string.IsNullOrEmpty(phoneCol) && r.ContainsKey(phoneCol)) ? r[phoneCol] : "";
                string adjVal = (!string.IsNullOrEmpty(adjCol) && r.ContainsKey(adjCol)) ? r[adjCol] : "";
                string key = ResolveContactKey(rawCsm);
                if (string.IsNullOrEmpty(key)) continue;

                string wa = NormalizePhoneForWhatsApp(phone);
                StoreOfficerContact contact = new StoreOfficerContact
                {
                    CanonicalKey = key,
                    RawCsmName = rawCsm,
                    OfficerName = name,
                    Phone = wa,
                    WaPhone = wa
                };
                bool isY = string.Equals((adjVal ?? "").Trim(), "Y", StringComparison.OrdinalIgnoreCase);
                List<KeyValuePair<StoreOfficerContact, bool>> bucket;
                if (!rawByCsm.TryGetValue(key, out bucket))
                {
                    bucket = new List<KeyValuePair<StoreOfficerContact, bool>>();
                    rawByCsm[key] = bucket;
                }
                bucket.Add(new KeyValuePair<StoreOfficerContact, bool>(contact, isY));
            }

            foreach (KeyValuePair<string, List<KeyValuePair<StoreOfficerContact, bool>>> kv in rawByCsm)
            {
                bool hasY = false;
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    if (kv.Value[i].Value) { hasY = true; break; }
                }
                List<StoreOfficerContact> finalContacts = new List<StoreOfficerContact>();
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    if (!hasY || kv.Value[i].Value) finalContacts.Add(kv.Value[i].Key);
                }
                map[kv.Key] = finalContacts;
            }
            return map;
        }
    }

    internal static class Step3Aggregator
    {
        private static readonly string[] BengaliDigits = new string[] { "০", "১", "২", "৩", "৪", "৫", "৬", "৭", "৮", "৯" };

        public static string ToBengaliNumber(int n)
        {
            string s = n.ToString(CultureInfo.InvariantCulture);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch >= '0' && ch <= '9') sb.Append(BengaliDigits[ch - '0']);
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        public static string FormatDestCsms(Dictionary<string, int> destCounts)
        {
            if (destCounts == null || destCounts.Count == 0) return "";
            List<KeyValuePair<string, int>> items = new List<KeyValuePair<string, int>>(destCounts);
            items.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
            {
                int cmp = b.Value.CompareTo(a.Value);
                return cmp != 0 ? cmp : string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
            });
            List<string> parts = new List<string>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                parts.Add(items[i].Key + " (" + items[i].Value.ToString(CultureInfo.InvariantCulture) + ")");
            }
            return string.Join(" - ", parts.ToArray());
        }

        public static List<CsmPhysicalCheckGroup> BuildGroups(
            List<InterTransferRow> rows,
            Dictionary<string, List<StoreOfficerContact>> contacts,
            int minQty,
            int maxCsms)
        {
            Dictionary<string, List<Step3PartItem>> partsByCsm = new Dictionary<string, List<Step3PartItem>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> displayByCsm = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (rows == null) return new List<CsmPhysicalCheckGroup>();

            for (int i = 0; i < rows.Count; i++)
            {
                InterTransferRow r = rows[i];
                if (r.AvailableEntries == null || r.AvailableEntries.Count == 0) continue;
                string reqKey = CsmNameNormalizer.CanonicalKey(r.ServiceCenter);
                int shown = 0;
                for (int j = 0; j < r.AvailableEntries.Count; j++)
                {
                    WebsStockEntry e = r.AvailableEntries[j];
                    if (e.NetQty < minQty) continue;
                    if (!string.IsNullOrEmpty(reqKey) && string.Equals(e.CanonicalKey, reqKey, StringComparison.OrdinalIgnoreCase)) continue;
                    if (maxCsms > 0 && shown >= maxCsms) break;
                    shown++;

                    List<Step3PartItem> csmParts;
                    if (!partsByCsm.TryGetValue(e.CanonicalKey, out csmParts))
                    {
                        csmParts = new List<Step3PartItem>();
                        partsByCsm[e.CanonicalKey] = csmParts;
                        displayByCsm[e.CanonicalKey] = e.DisplayName;
                    }

                    Step3PartItem part = null;
                    for (int p = 0; p < csmParts.Count; p++)
                    {
                        if (string.Equals(csmParts[p].SpareCode, r.SpareCode, StringComparison.OrdinalIgnoreCase))
                        {
                            part = csmParts[p];
                            break;
                        }
                    }
                    if (part == null)
                    {
                        part = new Step3PartItem
                        {
                            SpareCode = r.SpareCode,
                            PartsName = r.PartsName,
                            NetQty = (int)Math.Round(e.NetQty),
                            Selected = true,
                            RowStatus = "Pending",
                            PhysicalAvailQty = "pending",
                            DestCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
                            CapturedReplies = new List<Step3CapturedReply>(),
                            Requests = new List<string>()
                        };
                        csmParts.Add(part);
                    }
                    string destCsm = (r.ServiceCenter ?? "").Trim();
                    if (!string.IsNullOrEmpty(destCsm))
                    {
                        if (part.DestCounts == null) part.DestCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        int curCnt;
                        part.DestCounts.TryGetValue(destCsm, out curCnt);
                        part.DestCounts[destCsm] = curCnt + 1;
                    }
                    string reqLabel = (r.ServiceCenter ?? "") + " (" + (r.ServiceNo ?? "") + ")";
                    if (!part.Requests.Contains(reqLabel)) part.Requests.Add(reqLabel);
                }
            }

            List<CsmPhysicalCheckGroup> list = new List<CsmPhysicalCheckGroup>();
            foreach (KeyValuePair<string, List<Step3PartItem>> kv in partsByCsm)
            {
                string csmKey = kv.Key;
                string csmDisplay = displayByCsm[csmKey];
                List<StoreOfficerContact> csmContacts = null;
                if (contacts != null) contacts.TryGetValue(csmKey, out csmContacts);

                if (csmContacts == null || csmContacts.Count == 0)
                {
                    CsmPhysicalCheckGroup grp = new CsmPhysicalCheckGroup
                    {
                        RecipientKey = csmKey + "|",
                        CanonicalKey = csmKey,
                        CsmDisplay = csmDisplay,
                        OfficerName = "",
                        Phone = "",
                        WaPhone = "",
                        Selected = true,
                        SendStatus = "Pending",
                        ReplyStatus = "Pending",
                        CapturedReplies = new List<Step3CapturedReply>(),
                        Parts = kv.Value
                    };
                    grp.Message = BuildBengaliSms(grp);
                    list.Add(grp);
                }
                else
                {
                    for (int c = 0; c < csmContacts.Count; c++)
                    {
                        StoreOfficerContact ct = csmContacts[c];
                        CsmPhysicalCheckGroup grp = new CsmPhysicalCheckGroup
                        {
                            RecipientKey = csmKey + "|" + (ct.WaPhone ?? c.ToString(CultureInfo.InvariantCulture)),
                            CanonicalKey = csmKey,
                            CsmDisplay = csmDisplay,
                            OfficerName = ct.OfficerName ?? "",
                            Phone = ct.Phone ?? "",
                            WaPhone = ct.WaPhone ?? "",
                            Selected = true,
                            SendStatus = "Pending",
                            ReplyStatus = "Pending",
                            CapturedReplies = new List<Step3CapturedReply>(),
                            Parts = kv.Value
                        };
                        grp.Message = BuildBengaliSms(grp);
                        list.Add(grp);
                    }
                }
            }

            list.Sort(delegate(CsmPhysicalCheckGroup a, CsmPhysicalCheckGroup b)
            {
                int cmp = b.Parts.Count.CompareTo(a.Parts.Count);
                if (cmp != 0) return cmp;
                cmp = string.Compare(a.CsmDisplay, b.CsmDisplay, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : string.Compare(a.OfficerName, b.OfficerName, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        public static string BuildBengaliSms(CsmPhysicalCheckGroup grp)
        {
            List<Step3PartItem> selectedParts = new List<Step3PartItem>();
            if (grp != null && grp.Parts != null)
            {
                for (int i = 0; i < grp.Parts.Count; i++)
                {
                    if (grp.Parts[i].Selected) selectedParts.Add(grp.Parts[i]);
                }
            }
            if (selectedParts.Count == 0) return "";

            string officer = string.IsNullOrWhiteSpace(grp.OfficerName) ? "স্টোর অফিসার" : grp.OfficerName.Trim() + " ভাই";
            StringBuilder sb = new StringBuilder();
            sb.Append("আসসালামু আলাইকুম ").Append(officer).Append(",\n");
            sb.Append(grp.CsmDisplay).Append(" পয়েন্টে নিচের স্পেয়ার পার্টসগুলো ফিজিক্যালি স্টকে আছে কিনা একটু চেক করে জানাবেন প্লিজ (ইন্টার-ট্রান্সফারের জন্য):\n\n");
            for (int i = 0; i < selectedParts.Count; i++)
            {
                Step3PartItem p = selectedParts[i];
                sb.Append(ToBengaliNumber(i + 1)).Append(". ")
                  .Append(p.PartsName).Append(" (কোড: ").Append(p.SpareCode).Append(") — WEBS স্টক: ")
                  .Append(p.NetQty.ToString(CultureInfo.InvariantCulture)).Append(" টি | চাহিদা: ")
                  .Append(string.Join(", ", p.Requests.ToArray())).Append("\n");
            }
            sb.Append("\nপার্টসগুলো হাতে থাকলে দয়া করে জানাবেন। ধন্যবাদ।");
            return sb.ToString();
        }
    }

    internal static class WhatsAppBulkEngine
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public INPUTUNION u; }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        private const int SW_RESTORE = 9;
        private const uint INPUT_KEYBOARD = 1;
        private const ushort VK_RETURN = 0x0D;
        private const ushort VK_MENU = 0x12;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private static readonly Regex WhatsAppTitleRegex = new Regex(@"^(?:\(\d+\)\s*)?WhatsApp$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static bool IsWhatsAppWindowTitle(string title)
        {
            return !string.IsNullOrWhiteSpace(title) && WhatsAppTitleRegex.IsMatch(title.Trim());
        }

        public static bool IsWhatsAppProcessName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            string p = processName.Trim();
            return string.Equals(p, "WhatsApp", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p, "WhatsApp.Root", StringComparison.OrdinalIgnoreCase) ||
                   p.StartsWith("WhatsApp.", StringComparison.OrdinalIgnoreCase);
        }

        public static string BuildWhatsAppUri(string waPhone, string message)
        {
            string cleanPhone = (waPhone ?? "").Replace("+", "").Trim();
            return "whatsapp://send?phone=" + Uri.EscapeDataString(cleanPhone) + "&text=" + Uri.EscapeDataString(message ?? "");
        }

        public static void OpenAndSend(string waPhone, string message, bool autoEnter, int loadWaitMs)
        {
            string uri = BuildWhatsAppUri(waPhone, message);
            Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
            if (autoEnter)
            {
                Thread.Sleep(Math.Max(1500, loadWaitMs));
                IntPtr rootHwnd;
                IntPtr webViewHwnd;
                FocusWhatsAppWindows(out rootHwnd, out webViewHwnd);
                Thread.Sleep(300);

                bool sent = TryClickSendViaUia(webViewHwnd, rootHwnd, 3000);
                if (!sent)
                {
                    FindWhatsAppWindows(out rootHwnd, out webViewHwnd);
                    IntPtr target = webViewHwnd != IntPtr.Zero ? webViewHwnd : rootHwnd;
                    if (rootHwnd != IntPtr.Zero) BringWindowToFront(rootHwnd);
                    if (webViewHwnd != IntPtr.Zero) BringWindowToFront(webViewHwnd);
                    if (!TryFocusMessageEdit(webViewHwnd) && rootHwnd != IntPtr.Zero)
                    {
                        TryFocusMessageEdit(rootHwnd);
                    }
                    if (target != IntPtr.Zero)
                    {
                        Thread.Sleep(250);
                        SendEnterKey();
                    }
                }
            }
        }

        public static void FocusWhatsAppWindow()
        {
            IntPtr rootHwnd;
            IntPtr webViewHwnd;
            FocusWhatsAppWindows(out rootHwnd, out webViewHwnd);
        }

        private static void FocusWhatsAppWindows(out IntPtr rootHwnd, out IntPtr webViewHwnd)
        {
            FindWhatsAppWindows(out rootHwnd, out webViewHwnd);
            if (rootHwnd != IntPtr.Zero)
            {
                BringWindowToFront(rootHwnd);
            }
            if (webViewHwnd != IntPtr.Zero)
            {
                BringWindowToFront(webViewHwnd);
            }
        }

        private static void FindWhatsAppWindows(out IntPtr rootHwnd, out IntPtr webViewHwnd)
        {
            rootHwnd = IntPtr.Zero;
            webViewHwnd = IntPtr.Zero;
            Process[] procs = Process.GetProcesses();
            for (int i = 0; i < procs.Length; i++)
            {
                Process proc = procs[i];
                try
                {
                    IntPtr hWnd = proc.MainWindowHandle;
                    if (hWnd == IntPtr.Zero) continue;

                    string pName = proc.ProcessName ?? "";
                    string title = proc.MainWindowTitle ?? "";

                    if (IsWhatsAppProcessName(pName))
                    {
                        if (rootHwnd == IntPtr.Zero) rootHwnd = hWnd;
                    }
                    else if (string.Equals(pName, "msedgewebview2", StringComparison.OrdinalIgnoreCase) &&
                             IsWhatsAppWindowTitle(title))
                    {
                        if (webViewHwnd == IntPtr.Zero) webViewHwnd = hWnd;
                    }
                    else if (string.Equals(pName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                             IsWhatsAppWindowTitle(title))
                    {
                        if (rootHwnd == IntPtr.Zero) rootHwnd = hWnd;
                    }
                }
                catch { }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }
        }

        private static void BringWindowToFront(IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero) return;
            try
            {
                if (IsIconic(targetHwnd)) ShowWindow(targetHwnd, SW_RESTORE);

                IntPtr fgHwnd = GetForegroundWindow();
                uint dummy;
                uint fgThread = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out dummy) : 0;
                uint curThread = GetCurrentThreadId();
                if (fgThread != 0 && fgThread != curThread)
                {
                    AttachThreadInput(curThread, fgThread, true);
                    SetForegroundWindow(targetHwnd);
                    BringWindowToTop(targetHwnd);
                    AttachThreadInput(curThread, fgThread, false);
                }
                else
                {
                    SetForegroundWindow(targetHwnd);
                    BringWindowToTop(targetHwnd);
                }

                if (GetForegroundWindow() != targetHwnd)
                {
                    SendAltTap();
                    SetForegroundWindow(targetHwnd);
                    BringWindowToTop(targetHwnd);
                }
            }
            catch { }
        }

        private static void SendAltTap()
        {
            ushort scan = (ushort)MapVirtualKey(VK_MENU, 0);
            INPUT[] inputs = new INPUT[2];
            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].u.ki = new KEYBDINPUT { wVk = VK_MENU, wScan = scan, dwFlags = 0 };
            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].u.ki = new KEYBDINPUT { wVk = VK_MENU, wScan = scan, dwFlags = KEYEVENTF_KEYUP };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        private static AutomationElement FindSendButton(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            try
            {
                AutomationElement root = AutomationElement.FromHandle(hwnd);
                if (root == null) return null;

                System.Windows.Automation.Condition cond = new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.IsEnabledProperty, true));

                AutomationElementCollection buttons = root.FindAll(TreeScope.Descendants, cond);
                if (buttons == null) return null;

                for (int i = 0; i < buttons.Count; i++)
                {
                    AutomationElement btn = buttons[i];
                    try
                    {
                        string name = (btn.Current.Name ?? "").Trim();
                        if (string.Equals(name, "Send", StringComparison.OrdinalIgnoreCase) &&
                            !btn.Current.BoundingRectangle.IsEmpty)
                        {
                            return btn;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static bool TryFocusMessageEdit(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                AutomationElement root = AutomationElement.FromHandle(hwnd);
                if (root == null) return false;

                PropertyCondition cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
                AutomationElementCollection edits = root.FindAll(TreeScope.Descendants, cond);
                if (edits == null) return false;

                for (int i = 0; i < edits.Count; i++)
                {
                    AutomationElement edit = edits[i];
                    try
                    {
                        string name = edit.Current.Name ?? "";
                        if (name.IndexOf("Type a message", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            edit.SetFocus();
                            return true;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private static bool TryClickSendViaUia(IntPtr webViewHwnd, IntPtr rootHwnd, int pollMs)
        {
            int elapsed = 0;
            const int stepMs = 300;
            while (elapsed <= pollMs)
            {
                if (webViewHwnd == IntPtr.Zero && rootHwnd == IntPtr.Zero)
                {
                    FindWhatsAppWindows(out rootHwnd, out webViewHwnd);
                }

                AutomationElement btn = FindSendButton(webViewHwnd);
                IntPtr activeHwnd = webViewHwnd;
                if (btn == null && rootHwnd != IntPtr.Zero)
                {
                    btn = FindSendButton(rootHwnd);
                    activeHwnd = rootHwnd;
                }

                if (btn != null)
                {
                    try
                    {
                        object pat;
                        if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out pat))
                        {
                            ((InvokePattern)pat).Invoke();
                        }
                    }
                    catch { }

                    Thread.Sleep(450);
                    if (FindSendButton(activeHwnd) == null)
                    {
                        return true;
                    }

                    // Fallback if InvokePattern didn't submit: focus message box & send Enter
                    TryFocusMessageEdit(activeHwnd);
                    BringWindowToFront(activeHwnd);
                    Thread.Sleep(150);
                    SendEnterKey();
                    Thread.Sleep(400);
                    if (FindSendButton(activeHwnd) == null)
                    {
                        return true;
                    }
                    return false;
                }

                if (elapsed >= pollMs) break;
                Thread.Sleep(stepMs);
                elapsed += stepMs;
            }
            return false;
        }

        public static void SendEnterKey()
        {
            ushort scan = (ushort)MapVirtualKey(VK_RETURN, 0);
            INPUT[] inputs = new INPUT[2];
            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].u.ki = new KEYBDINPUT { wVk = VK_RETURN, wScan = scan, dwFlags = 0 };
            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].u.ki = new KEYBDINPUT { wVk = VK_RETURN, wScan = scan, dwFlags = KEYEVENTF_KEYUP };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }
    }

    internal sealed class Step3CaptureContactResult
    {
        public bool SearchOk { get; set; }
        public string MatchedTitle { get; set; }
        public string Reason { get; set; }
        public List<Step3CapturedReply> Replies { get; set; }
        public Dictionary<string, object> DebugInfo { get; set; }
    }

    internal static class Step3ReceiverParser
    {
        public static List<string> BuildSearchVariants(string rawInput)
        {
            List<string> variants = new List<string>();
            string trimmed = (rawInput ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmed)) variants.Add(trimmed);

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (char.IsDigit(trimmed[i])) sb.Append(trimmed[i]);
            }
            string digits = sb.ToString();
            if (digits.Length >= 10)
            {
                string local = "0" + digits.Substring(digits.Length - 10);
                if (!variants.Contains(local)) variants.Add(local);
            }
            if (!string.IsNullOrEmpty(digits) && !variants.Contains(digits))
            {
                variants.Add(digits);
            }
            return variants;
        }

        public static bool TryParsePrePlain(string prePlain, out DateTime parsedDt, out string tsText, out string sender)
        {
            parsedDt = DateTime.MinValue;
            tsText = "";
            sender = "";
            if (string.IsNullOrWhiteSpace(prePlain)) return false;

            int open = prePlain.IndexOf('[');
            int close = prePlain.IndexOf(']');
            if (open < 0 || close <= open) return false;

            tsText = prePlain.Substring(open + 1, close - open - 1).Trim();
            string rest = prePlain.Substring(close + 1).Trim();
            if (rest.EndsWith(":", StringComparison.Ordinal)) rest = rest.Substring(0, rest.Length - 1).Trim();
            sender = rest;

            string[] formats = new string[]
            {
                "h:mm tt, M/d/yyyy",
                "hh:mm tt, M/d/yyyy",
                "H:mm, M/d/yyyy",
                "HH:mm, M/d/yyyy",
                "h:mm tt, d/M/yyyy",
                "hh:mm tt, d/M/yyyy",
                "H:mm, d/M/yyyy",
                "HH:mm, d/M/yyyy",
                "M/d/yyyy, h:mm tt",
                "M/d/yyyy, hh:mm tt",
                "d/M/yyyy, h:mm tt",
                "d/M/yyyy, H:mm",
                "M/d/yyyy, H:mm",
                "h:mm:ss tt, M/d/yyyy",
                "H:mm:ss, M/d/yyyy"
            };

            if (DateTime.TryParseExact(tsText, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out parsedDt))
                return true;
            if (DateTime.TryParse(tsText, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out parsedDt))
                return true;
            if (DateTime.TryParse(tsText, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out parsedDt))
                return true;

            return false;
        }

        public static List<Step3CapturedReply> FilterTimelineReplies(
            IEnumerable<Step3CapturedReply> items,
            DateTime fromDt,
            DateTime toDt,
            bool onlyIncoming,
            string sentMessage)
        {
            DateTime fromFloor = new DateTime(fromDt.Year, fromDt.Month, fromDt.Day, fromDt.Hour, fromDt.Minute, 0);
            DateTime toCeil = new DateTime(toDt.Year, toDt.Month, toDt.Day, toDt.Hour, toDt.Minute, 59);
            string sentTrim = (sentMessage ?? "").Trim();

            List<Step3CapturedReply> filtered = new List<Step3CapturedReply>();
            if (items == null) return filtered;

            foreach (Step3CapturedReply m in items)
            {
                if (m == null || !m.HasTimestamp) continue;
                if (m.Timestamp < fromFloor || m.Timestamp > toCeil) continue;
                if (onlyIncoming && !m.Incoming) continue;
                if (!m.Incoming && !string.IsNullOrEmpty(sentTrim) && string.Equals((m.Text ?? "").Trim(), sentTrim, StringComparison.Ordinal))
                    continue;
                filtered.Add(m);
            }

            filtered.Sort(delegate(Step3CapturedReply a, Step3CapturedReply b)
            {
                return a.Timestamp.CompareTo(b.Timestamp);
            });
            return filtered;
        }
    }

    internal sealed class Step3WhatsAppWebForm : Form
    {
        private readonly WebView2 webView = new WebView2();
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
        private bool webViewReady;
        private bool initStarted;
        private string initError = "";
        internal bool AllowDisposeClose;

        public Step3WhatsAppWebForm()
        {
            Text = "Inter-Transfer - WhatsApp Web Receiver";
            Size = new Size(980, 680);
            MinimumSize = new Size(760, 520);
            StartPosition = FormStartPosition.CenterScreen;
            webView.Dock = DockStyle.Fill;
            Controls.Add(webView);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!AllowDisposeClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        public void ShowAndBringFront()
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
            Task ignored = StartWebViewInitAsync();
        }

        private Task initTask;

        private Task StartWebViewInitAsync()
        {
            if (initTask != null) return initTask;
            initTask = StartWebViewInitCoreAsync();
            return initTask;
        }

        private async Task StartWebViewInitCoreAsync()
        {
            if (initStarted) return;
            initStarted = true;
            try
            {
                string userData = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WhatsAppWebSession");
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userData);
                await webView.EnsureCoreWebView2Async(env);
                webView.CoreWebView2.NavigationCompleted += delegate(object s, CoreWebView2NavigationCompletedEventArgs e)
                {
                    if (e.IsSuccess) webViewReady = true;
                };
                webView.CoreWebView2.Navigate("https://web.whatsapp.com");
            }
            catch (Exception ex)
            {
                initError = ex.Message;
                throw;
            }
        }

        public async Task EnsureReadyAsync(CancellationToken token, Action<string> logCallback)
        {
            ShowAndBringFront();
            await StartWebViewInitAsync();

            if (!string.IsNullOrEmpty(initError))
            {
                throw new InvalidOperationException("WebView2 failed: " + initError);
            }

            int waited = 0;
            while (!webViewReady && waited < 25000)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(300, token);
                waited += 300;
            }
            if (!webViewReady)
            {
                throw new TimeoutException("Timed out waiting for WhatsApp Web to load.");
            }

            string readyCheckJs = @"
(function() {
    function visible(el) {
        if (!el) return false;
        var r = el.getBoundingClientRect();
        return r.width > 20 && r.height > 10;
    }
    var searchSelectors = [
        'input[aria-label*=""Search"" i]',
        'input[placeholder*=""Search"" i]',
        'div[contenteditable=""true""][data-tab=""3""]',
        'div[contenteditable=""true""][aria-label*=""Search"" i]',
        'input[type=""text""]'
    ];
    for (var i = 0; i < searchSelectors.length; i++) {
        var el = document.querySelector(searchSelectors[i]);
        if (el && !(el.closest && el.closest('#main')) && visible(el)) return 'READY';
    }
    var qr = document.querySelector('canvas[aria-label*=""Scan""], div[data-ref] canvas');
    if (qr && visible(qr)) return 'QR';
    return 'LOADING';
})();";

            bool loggedLoading = false;
            bool loggedQr = false;
            int domWait = 0;
            while (domWait < 60000)
            {
                token.ThrowIfCancellationRequested();
                string stRaw = await webView.CoreWebView2.ExecuteScriptAsync(readyCheckJs);
                string st = string.IsNullOrEmpty(stRaw) || stRaw == "null" ? "" : serializer.Deserialize<string>(stRaw);
                if (st == "READY")
                {
                    await Task.Delay(500, token);
                    return;
                }
                if (st == "QR")
                {
                    if (!loggedQr && logCallback != null)
                    {
                        logCallback("WhatsApp Web needs login — please scan QR code in the Receiver window...");
                        loggedQr = true;
                    }
                }
                else
                {
                    if (!loggedLoading && logCallback != null)
                    {
                        logCallback("Waiting for WhatsApp Web chats to finish loading...");
                        loggedLoading = true;
                    }
                }
                await Task.Delay(600, token);
                domWait += 600;
            }
            throw new TimeoutException("WhatsApp Web chats did not finish loading in time.");
        }

        private async Task CdpClickAsync(double x, double y)
        {
            string sx = x.ToString("F2", CultureInfo.InvariantCulture);
            string sy = y.ToString("F2", CultureInfo.InvariantCulture);

            string pressParams = string.Format(
                CultureInfo.InvariantCulture,
                "{{\"type\":\"mousePressed\",\"x\":{0},\"y\":{1},\"button\":\"left\",\"clickCount\":1}}",
                sx, sy);
            string releaseParams = string.Format(
                CultureInfo.InvariantCulture,
                "{{\"type\":\"mouseReleased\",\"x\":{0},\"y\":{1},\"button\":\"left\",\"clickCount\":1}}",
                sx, sy);

            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", pressParams);
            await Task.Delay(50);
            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", releaseParams);
        }

        private async Task CdpClearAndTypeAsync(string text)
        {
            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent",
                "{\"type\":\"keyDown\",\"modifiers\":2,\"windowsVirtualKeyCode\":65,\"key\":\"a\",\"code\":\"KeyA\"}");
            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent",
                "{\"type\":\"keyUp\",\"modifiers\":2,\"windowsVirtualKeyCode\":65,\"key\":\"a\",\"code\":\"KeyA\"}");
            await Task.Delay(40);

            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent",
                "{\"type\":\"keyDown\",\"windowsVirtualKeyCode\":8,\"key\":\"Backspace\",\"code\":\"Backspace\"}");
            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Input.dispatchKeyEvent",
                "{\"type\":\"keyUp\",\"windowsVirtualKeyCode\":8,\"key\":\"Backspace\",\"code\":\"Backspace\"}");
            await Task.Delay(80);

            Dictionary<string, object> payloadObj = new Dictionary<string, object>();
            payloadObj["text"] = text;
            await webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.insertText", serializer.Serialize(payloadObj));
        }

        private Dictionary<string, object> ParseScriptJson(string rawJson)
        {
            if (string.IsNullOrEmpty(rawJson) || rawJson == "null") return null;
            string unescaped = serializer.Deserialize<string>(rawJson);
            if (string.IsNullOrEmpty(unescaped)) return null;
            return serializer.Deserialize<Dictionary<string, object>>(unescaped);
        }

        private static bool GetBool(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return false;
            return Convert.ToBoolean(dict[key], CultureInfo.InvariantCulture);
        }

        private static double GetDouble(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return 0;
            return Convert.ToDouble(dict[key], CultureInfo.InvariantCulture);
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return "";
            return Convert.ToString(dict[key], CultureInfo.InvariantCulture) ?? "";
        }

        private async Task<Dictionary<string, object>> SearchAndOpenChatAsync(string query, CancellationToken token)
        {
            ShowAndBringFront();
            webView.Focus();
            await Task.Delay(120, token);

            string findBoxJs = @"
(function() {
    function inMain(el) { return !!(el && el.closest && el.closest('#main')); }
    function visibleCenter(el, tag) {
        if (!el || inMain(el)) return null;
        var r = el.getBoundingClientRect();
        if (r.width < 20 || r.height < 10) return null;
        var isInput = (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA');
        return { ok: true, x: r.left + r.width / 2, y: r.top + r.height / 2, tag: tag, isInput: isInput };
    }
    var candidates = [
        [document.querySelector('input[aria-label*=""Search"" i]'), 'input-aria'],
        [document.querySelector('input[placeholder*=""Search"" i]'), 'input-placeholder'],
        [document.querySelector('div[contenteditable=""true""][data-tab=""3""]'), 'ce-tab3'],
        [document.querySelector('div[contenteditable=""true""][aria-label*=""Search"" i]'), 'ce-aria']
    ];
    var inputs = document.querySelectorAll('input[type=""text""]');
    for (var i = 0; i < inputs.length; i++) candidates.push([inputs[i], 'input-text']);

    var editables = document.querySelectorAll('[contenteditable=""true""], [role=""textbox""]');
    for (var j = 0; j < editables.length; j++) {
        var er = editables[j].getBoundingClientRect();
        if (er.left < window.innerWidth * 0.45 && er.top < 220) {
            candidates.push([editables[j], 'left-editable']);
        }
    }

    for (var k = 0; k < candidates.length; k++) {
        var res = visibleCenter(candidates[k][0], candidates[k][1]);
        if (res) return JSON.stringify(res);
    }

    var all = document.querySelectorAll('div, span, p');
    for (var m = 0; m < all.length; m++) {
        var txt = (all[m].innerText || '').trim();
        if (txt === 'Search or start a new chat' && !inMain(all[m])) {
            var r = all[m].getBoundingClientRect();
            if (r.width > 30 && r.height > 10) {
                return JSON.stringify({ ok: true, x: r.left + r.width / 2, y: r.top + r.height / 2, tag: 'placeholder-text', isInput: false });
            }
        }
    }
    return JSON.stringify({ ok: false, reason: 'NO_SEARCH_BOX' });
})();";

            string boxRaw = await webView.CoreWebView2.ExecuteScriptAsync(findBoxJs);
            Dictionary<string, object> boxData = ParseScriptJson(boxRaw);
            if (!GetBool(boxData, "ok"))
            {
                Dictionary<string, object> fail = new Dictionary<string, object>();
                fail["ok"] = false;
                fail["reason"] = "NO_SEARCH_BOX";
                return fail;
            }

            double bx = GetDouble(boxData, "x");
            double by = GetDouble(boxData, "y");
            string boxTag = GetString(boxData, "tag");
            bool isInput = GetBool(boxData, "isInput");

            await CdpClickAsync(bx, by);
            await Task.Delay(150, token);

            string boxValue = "";
            if (isInput)
            {
                string serializedQuery = serializer.Serialize(query);
                string setInputJs = string.Format(CultureInfo.InvariantCulture, @"
(function() {{
    var target = document.elementFromPoint({0}, {1});
    var el = (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA')) ? target :
             (document.activeElement && (document.activeElement.tagName === 'INPUT' || document.activeElement.tagName === 'TEXTAREA') ? document.activeElement :
              document.querySelector('input[type=""text""]'));
    if (!el) return '';
    el.focus();
    var setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
    setter.call(el, {2});
    el.dispatchEvent(new Event('input', {{ bubbles: true }}));
    el.dispatchEvent(new Event('change', {{ bubbles: true }}));
    return el.value || '';
}})();", bx.ToString("F2", CultureInfo.InvariantCulture), by.ToString("F2", CultureInfo.InvariantCulture), serializedQuery);

                string valRaw = await webView.CoreWebView2.ExecuteScriptAsync(setInputJs);
                boxValue = string.IsNullOrEmpty(valRaw) || valRaw == "null" ? "" : serializer.Deserialize<string>(valRaw);
                if (boxValue != query)
                {
                    await CdpClearAndTypeAsync(query);
                    boxValue = query;
                }
            }
            else
            {
                string focusCeJs = string.Format(CultureInfo.InvariantCulture, @"
(function() {{
    var el = document.elementFromPoint({0}, {1});
    if (el && el.focus) el.focus();
}})();", bx.ToString("F2", CultureInfo.InvariantCulture), by.ToString("F2", CultureInfo.InvariantCulture));
                await webView.CoreWebView2.ExecuteScriptAsync(focusCeJs);
                await CdpClearAndTypeAsync(query);
                boxValue = query;
            }

            await Task.Delay(2200, token);

            string findResultJs = @"
(function() {
    var pane = document.querySelector('#pane-side') || document.body;
    var paneText = (pane.innerText || '');
    if (paneText.indexOf('No chats, contacts or messages found') !== -1) {
        return JSON.stringify({ ok: false, reason: 'NO_RESULTS' });
    }

    var skipPrefixes = [
        'CHATS', 'CONTACTS', 'MESSAGES', 'GROUPS', 'SEARCHING', 'LOOKING FOR',
        'ALL', 'UNREAD', 'FAVORITES', 'GET WHATSAPP', 'MESSAGE AND CALL NOTIFICATIONS'
    ];
    function shouldSkip(t) {
        if (!t) return true;
        var up = t.trim().toUpperCase();
        for (var s = 0; s < skipPrefixes.length; s++) {
            if (up === skipPrefixes[s] || up.indexOf(skipPrefixes[s] + '\n') === 0 || up.indexOf(skipPrefixes[s] + ' ') === 0) {
                return true;
            }
        }
        return false;
    }

    var valid = [];
    var seen = [];
    function addCandidate(el) {
        if (!el || (el.closest && el.closest('#main'))) return;
        for (var s = 0; s < seen.length; s++) { if (seen[s] === el) return; }
        seen.push(el);
        var r = el.getBoundingClientRect();
        if (r.left >= window.innerWidth * 0.45 || r.top <= 110 || r.height < 45 || r.width < 80) return;
        var t = (el.innerText || '').trim();
        if (shouldSkip(t)) return;
        var titleEl = el.querySelector('span[title]');
        var title = titleEl ? titleEl.getAttribute('title') : t.split('\n')[0];
        valid.push({ top: r.top, x: r.left + r.width / 2, y: r.top + r.height / 2, title: title });
    }

    var rowItems = document.querySelectorAll('#pane-side div[role=""row""], #pane-side div[role=""listitem""], div[role=""row""], div[role=""listitem""]');
    for (var i = 0; i < rowItems.length; i++) {
        addCandidate(rowItems[i]);
    }

    if (valid.length === 0) {
        var titleSpans = document.querySelectorAll('#pane-side span[title], span[title]');
        for (var j = 0; j < titleSpans.length; j++) {
            var sp = titleSpans[j];
            if (sp.closest && sp.closest('#main')) continue;
            var sr = sp.getBoundingClientRect();
            if (sr.left >= window.innerWidth * 0.45 || sr.top <= 110) continue;
            var cur = sp.parentElement;
            while (cur && cur !== document.body) {
                var cr = cur.getBoundingClientRect();
                if (cr.height >= 45 && cr.height <= 140 && cr.width >= 100) {
                    addCandidate(cur);
                    break;
                }
                cur = cur.parentElement;
            }
        }
    }

    if (valid.length === 0) {
        return JSON.stringify({ ok: false, reason: 'NO_RESULTS' });
    }

    valid.sort(function(a, b) { return a.top - b.top; });
    var first = valid[0];
    return JSON.stringify({ ok: true, x: first.x, y: first.y, title: first.title, count: valid.length });
})();";

            string resRaw = await webView.CoreWebView2.ExecuteScriptAsync(findResultJs);
            Dictionary<string, object> resData = ParseScriptJson(resRaw);
            if (resData == null)
            {
                resData = new Dictionary<string, object>();
                resData["ok"] = false;
                resData["reason"] = "PARSE_ERROR";
            }
            resData["boxTag"] = boxTag;
            resData["boxValue"] = boxValue;
            resData["query"] = query;
            return resData;
        }

        private async Task<Dictionary<string, object>> ReadVisibleChatMessagesAsync()
        {
            string readAllJs = @"
(function() {
    var main = document.querySelector('#main');
    if (!main) return JSON.stringify({ ok: false, reason: 'NO_MAIN' });

    function inHeaderOrFooter(el) {
        return !!(el.closest && (el.closest('header') || el.closest('footer')));
    }

    var headerName = '';
    var header = main.querySelector('header');
    if (header) {
        var spans = header.querySelectorAll('span[title], span[dir=""auto""]');
        for (var h = 0; h < spans.length; h++) {
            var ht = (spans[h].getAttribute('title') || spans[h].innerText || '').trim();
            if (!ht) continue;
            var low = ht.toLowerCase();
            if (low === 'business account' || low.indexOf('click here') !== -1 || low === 'online' || low === 'typing...') continue;
            headerName = ht;
            break;
        }
    }

    var preNodes = [];
    var allPre = main.querySelectorAll('[data-pre-plain-text]');
    for (var i = 0; i < allPre.length; i++) {
        if (!inHeaderOrFooter(allPre[i])) {
            var pr = allPre[i].getBoundingClientRect();
            if (pr.height > 8) preNodes.push(allPre[i]);
        }
    }

    var strategy = 'data-pre-plain-text';
    var chosen = preNodes;
    if (chosen.length === 0) {
        strategy = 'role-row';
        var allRows = main.querySelectorAll('div[role=""row""]');
        for (var r = 0; r < allRows.length; r++) {
            if (!inHeaderOrFooter(allRows[r])) {
                var rr = allRows[r].getBoundingClientRect();
                if (rr.height > 20 && (allRows[r].innerText || '').trim()) chosen.push(allRows[r]);
            }
        }
    }

    var mr = main.getBoundingClientRect();
    var mainCenterX = mr.left + mr.width / 2;
    var items = [];

    for (var k = 0; k < chosen.length; k++) {
        var node = chosen[k];
        var row = (node.closest && node.closest('div[role=""row""]')) || node;
        var prePlain = node.getAttribute('data-pre-plain-text') || '';
        if (!prePlain) {
            var preEl = row.querySelector('[data-pre-plain-text]');
            if (preEl) prePlain = preEl.getAttribute('data-pre-plain-text') || '';
        }

        var text = '';
        var selSpans = node.querySelectorAll('span.selectable-text');
        if (selSpans.length === 0 && row !== node) selSpans = row.querySelectorAll('span.selectable-text');
        for (var t = selSpans.length - 1; t >= 0; t--) {
            var st = (selSpans[t].innerText || '').trim();
            if (st) { text = st; break; }
        }
        if (!text) text = (node.innerText || '').trim();
        if (!text) continue;

        var dataId = '';
        var idHolder = row.getAttribute('data-id') ? row : (row.closest('[data-id]') || row.querySelector('[data-id]'));
        if (idHolder) dataId = idHolder.getAttribute('data-id') || '';

        var isIncoming = true;
        if (dataId.indexOf('true_') === 0) isIncoming = false;
        else if (dataId.indexOf('false_') === 0) isIncoming = true;
        else if (row.classList && row.classList.contains('message-out')) isIncoming = false;
        else if (row.classList && row.classList.contains('message-in')) isIncoming = true;
        else if (row.querySelector('span[data-icon*=""check""], span[data-icon*=""dblcheck""], span[data-icon*=""msg-time""]')) isIncoming = false;
        else {
            var nr = node.getBoundingClientRect();
            isIncoming = (nr.left + nr.width / 2) <= mainCenterX;
        }

        items.push({
            prePlain: prePlain,
            text: text,
            incoming: isIncoming
        });
    }

    var scroller = null;
    var divs = main.querySelectorAll('div');
    var bestH = 0;
    for (var d = 0; d < divs.length; d++) {
        var dv = divs[d];
        if (inHeaderOrFooter(dv)) continue;
        if (dv.scrollHeight > dv.clientHeight + 40 && dv.clientHeight > bestH) {
            bestH = dv.clientHeight;
            scroller = dv;
        }
    }

    var scrollTop = scroller ? scroller.scrollTop : 0;
    var canScrollUp = scroller ? (scroller.scrollTop > 2) : false;

    return JSON.stringify({
        ok: true,
        headerName: headerName,
        strategy: strategy,
        scrollTop: scrollTop,
        canScrollUp: canScrollUp,
        items: items
    });
})();";

            string raw = await webView.CoreWebView2.ExecuteScriptAsync(readAllJs);
            Dictionary<string, object> data = ParseScriptJson(raw);
            if (data == null)
            {
                data = new Dictionary<string, object>();
                data["ok"] = false;
                data["reason"] = "PARSE_ERROR";
            }
            return data;
        }

        private async Task ScrollMainUpAsync()
        {
            string scrollJs = @"
(function() {
    var main = document.querySelector('#main');
    if (!main) return false;
    var divs = main.querySelectorAll('div');
    var scroller = null;
    var bestH = 0;
    for (var d = 0; d < divs.length; d++) {
        var dv = divs[d];
        if (dv.closest && (dv.closest('header') || dv.closest('footer'))) continue;
        if (dv.scrollHeight > dv.clientHeight + 40 && dv.clientHeight > bestH) {
            bestH = dv.clientHeight;
            scroller = dv;
        }
    }
    if (!scroller || scroller.scrollTop <= 0) return false;
    var step = Math.max(300, Math.floor(scroller.clientHeight * 0.8));
    scroller.scrollTop = Math.max(0, scroller.scrollTop - step);
    return true;
})();";
            await webView.CoreWebView2.ExecuteScriptAsync(scrollJs);
        }

        public async Task<Step3CaptureContactResult> CaptureForContactAsync(
            string phone,
            string sentMessage,
            DateTime fromDt,
            DateTime toDt,
            bool onlyIncoming,
            CancellationToken token,
            Action<string> logCallback)
        {
            await EnsureReadyAsync(token, logCallback);

            List<string> variants = Step3ReceiverParser.BuildSearchVariants(phone);
            Dictionary<string, object> searchData = null;
            for (int i = 0; i < variants.Count; i++)
            {
                if (token.IsCancellationRequested) break;
                searchData = await SearchAndOpenChatAsync(variants[i], token);
                if (GetBool(searchData, "ok")) break;
                if (GetString(searchData, "reason") == "NO_SEARCH_BOX") break;
            }

            if (!GetBool(searchData, "ok"))
            {
                return new Step3CaptureContactResult
                {
                    SearchOk = false,
                    Reason = GetString(searchData, "reason"),
                    Replies = new List<Step3CapturedReply>(),
                    DebugInfo = searchData
                };
            }

            double rx = GetDouble(searchData, "x");
            double ry = GetDouble(searchData, "y");
            string matchedTitle = GetString(searchData, "title");
            if (logCallback != null) logCallback("Opened chat: " + matchedTitle);

            webView.Focus();
            await CdpClickAsync(rx, ry);
            await Task.Delay(1500, token);

            DateTime fromFloor = new DateTime(fromDt.Year, fromDt.Month, fromDt.Day, fromDt.Hour, fromDt.Minute, 0);
            Dictionary<string, Step3CapturedReply> byKey = new Dictionary<string, Step3CapturedReply>();
            string resolvedContact = matchedTitle;
            DateTime earliestParsed = DateTime.MaxValue;

            for (int step = 0; step < 8; step++)
            {
                if (token.IsCancellationRequested) break;
                Dictionary<string, object> readData = await ReadVisibleChatMessagesAsync();
                if (!GetBool(readData, "ok")) break;

                if (string.IsNullOrEmpty(resolvedContact))
                    resolvedContact = GetString(readData, "headerName");

                ArrayList itemsList = readData.ContainsKey("items") ? readData["items"] as ArrayList : null;
                if (itemsList != null)
                {
                    for (int idx = 0; idx < itemsList.Count; idx++)
                    {
                        Dictionary<string, object> dict = itemsList[idx] as Dictionary<string, object>;
                        if (dict == null) continue;

                        string prePlain = GetString(dict, "prePlain");
                        string text = GetString(dict, "text");
                        bool incoming = GetBool(dict, "incoming");
                        if (string.IsNullOrWhiteSpace(text)) continue;

                        DateTime parsedDt;
                        string tsText;
                        string sender;
                        bool hasTs = Step3ReceiverParser.TryParsePrePlain(prePlain, out parsedDt, out tsText, out sender);
                        if (hasTs && parsedDt < earliestParsed) earliestParsed = parsedDt;

                        if (string.IsNullOrEmpty(sender))
                            sender = incoming ? (string.IsNullOrEmpty(resolvedContact) ? phone : resolvedContact) : "You";

                        string dedupKey = (!string.IsNullOrEmpty(prePlain) ? prePlain : tsText) + "|" + text;
                        if (!byKey.ContainsKey(dedupKey))
                        {
                            byKey[dedupKey] = new Step3CapturedReply
                            {
                                Timestamp = parsedDt,
                                HasTimestamp = hasTs,
                                TimestampText = string.IsNullOrEmpty(tsText) ? "(no timestamp)" : tsText,
                                Sender = sender,
                                Incoming = incoming,
                                Text = text,
                                DedupKey = dedupKey
                            };
                        }
                    }
                }

                bool canScrollUp = GetBool(readData, "canScrollUp");
                double scrollTop = GetDouble(readData, "scrollTop");
                if ((earliestParsed != DateTime.MaxValue && earliestParsed <= fromFloor) || !canScrollUp || scrollTop <= 0)
                    break;

                await ScrollMainUpAsync();
                await Task.Delay(700, token);
            }

            List<Step3CapturedReply> filtered = Step3ReceiverParser.FilterTimelineReplies(
                byKey.Values, fromDt, toDt, onlyIncoming, sentMessage);

            return new Step3CaptureContactResult
            {
                SearchOk = true,
                MatchedTitle = string.IsNullOrEmpty(resolvedContact) ? matchedTitle : resolvedContact,
                Replies = filtered,
                DebugInfo = searchData
            };
        }
    }

    internal sealed class Step3WhatsAppReceiverHost : IDisposable
    {
        private readonly object initLock = new object();
        private Thread uiThread;
        private Step3WhatsAppWebForm form;
        private ManualResetEventSlim readyEvent;
        private bool disposed;

        private void EnsureThreadStarted()
        {
            lock (initLock)
            {
                if (disposed) throw new ObjectDisposedException("Step3WhatsAppReceiverHost");
                if (uiThread != null && form != null && !form.IsDisposed) return;

                readyEvent = new ManualResetEventSlim(false);
                uiThread = new Thread(delegate()
                {
                    Application.EnableVisualStyles();
                    Step3WhatsAppWebForm f = new Step3WhatsAppWebForm();
                    IntPtr dummyHandle = f.Handle;
                    form = f;
                    readyEvent.Set();
                    Application.Run(f);
                });
                uiThread.IsBackground = true;
                uiThread.SetApartmentState(ApartmentState.STA);
                uiThread.Start();
            }
            readyEvent.Wait();
        }

        public void ShowWindow()
        {
            EnsureThreadStarted();
            form.BeginInvoke(new Action(delegate()
            {
                form.ShowAndBringFront();
            }));
        }

        public Task<Step3CaptureContactResult> CaptureForContactAsync(
            string phone,
            string sentMessage,
            DateTime fromDt,
            DateTime toDt,
            bool onlyIncoming,
            CancellationToken token,
            Action<string> logCallback)
        {
            EnsureThreadStarted();
            TaskCompletionSource<Step3CaptureContactResult> tcs = new TaskCompletionSource<Step3CaptureContactResult>();

            form.BeginInvoke(new Action(async delegate()
            {
                try
                {
                    Step3CaptureContactResult res = await form.CaptureForContactAsync(
                        phone, sentMessage, fromDt, toDt, onlyIncoming, token, logCallback);
                    tcs.TrySetResult(res);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }));

            return tcs.Task;
        }

        public void Dispose()
        {
            disposed = true;
            Step3WhatsAppWebForm f = form;
            if (f != null && !f.IsDisposed)
            {
                try
                {
                    f.BeginInvoke(new Action(delegate()
                    {
                        f.AllowDisposeClose = true;
                        f.Close();
                    }));
                }
                catch { }
            }
        }
    }

    #endregion

    #region LocalWebAppHost

    internal sealed class LocalWebAppHost : IDisposable
    {
        private readonly HttpListener listener = new HttpListener();
        private readonly SomApiClient apiClient = new SomApiClient();
        private readonly WebsApiClient websClient = new WebsApiClient();
        private readonly object stateLock = new object();

        private string sessionToken;
        private string sessionUser;
        private string currentProduct = "computer";
        private List<Dictionary<string, object>> cachedP1Output = new List<Dictionary<string, object>>();
        private DateTime? cachedLastCalcAt;
        private string cachedLastCalcText = "—";
        private readonly Dictionary<string, SpareStockResult> stockBySpareCode = new Dictionary<string, SpareStockResult>(StringComparer.OrdinalIgnoreCase);

        private CancellationTokenSource websCts;
        private bool websBusy;
        private int websDone;
        private int websTotal;
        private string websMessage = "";
        private string websError = "";

        private string step3FileName = "";
        private List<string> step3Headers = new List<string>();
        private List<Dictionary<string, string>> step3RawRows = new List<Dictionary<string, string>>();
        private string step3CsmCol = "";
        private string step3NameCol = "";
        private string step3PhoneCol = "";
        private Dictionary<string, List<StoreOfficerContact>> step3Contacts = new Dictionary<string, List<StoreOfficerContact>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CsmPhysicalCheckGroup> step3GroupsByCsm = new Dictionary<string, CsmPhysicalCheckGroup>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource step3Cts;
        private bool step3Busy;
        private string step3StatusMsg = "Ready";
        private bool step3AutoLoaded;

        private readonly Step3WhatsAppReceiverHost step3RxHost = new Step3WhatsAppReceiverHost();
        private CancellationTokenSource step3RxCts;
        private bool step3RxBusy;
        private string step3RxStatusMsg = "Ready";
        private readonly List<string> step3RxLogs = new List<string>();
        private readonly object step3RxLogFileLock = new object();
        private readonly string step3RepliesLogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "step3_replies_log.csv");
        private readonly string updateStatePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "update_state.json");
        private const string GitHubRepo = "seumwrathchild-dot/InterTransferTool";
        private const string GitHubBranch = "main";
        private string activeVersion = "10.35.0";
        private string lastGithubCommitSha = "";
        private readonly List<Dictionary<string, object>> installedUpdates = new List<Dictionary<string, object>>();
        private List<Dictionary<string, object>> savedColumnLayout = new List<Dictionary<string, object>>();
        private readonly Dictionary<string, string> savedPhysicalQtyByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public LocalWebAppHost()
        {
            LoadUpdateState();
        }

        private volatile bool shutdownRequested;
        private Thread acceptThread;

        public string Url { get; private set; }
        public bool IsShutdownRequested { get { return shutdownRequested; } }

        public void Start()
        {
            int port = FindFreePort();
            Url = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/";
            listener.Prefixes.Add(Url);
            listener.Start();

            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();
        }

        public void Dispose()
        {
            shutdownRequested = true;
            try { if (websCts != null) websCts.Cancel(); } catch { }
            try { if (step3RxCts != null) step3RxCts.Cancel(); } catch { }
            try { step3RxHost.Dispose(); } catch { }
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
        }

        private static int FindFreePort()
        {
            TcpListener tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        private void AcceptLoop()
        {
            while (!shutdownRequested && listener.IsListening)
            {
                try
                {
                    HttpListenerContext ctx = listener.GetContext();
                    ThreadPool.QueueUserWorkItem(delegate { HandleContext(ctx); });
                }
                catch
                {
                    break;
                }
            }
        }

        private void HandleContext(HttpListenerContext ctx)
        {
            try
            {
                string path = ctx.Request.Url.AbsolutePath ?? "/";
                string method = (ctx.Request.HttpMethod ?? "GET").ToUpperInvariant();

                if (method == "GET" && path == "/")
                {
                    WriteText(ctx.Response, 200, "text/html; charset=utf-8", BuildHtmlPage());
                    return;
                }

                if (method == "GET" && path == "/api/state")
                {
                    int minQty = ParseQueryInt(ctx.Request.QueryString["minQty"], 1);
                    int maxCsms = ParseQueryInt(ctx.Request.QueryString["maxCsms"], 0);
                    WriteJson(ctx.Response, 200, BuildStateObject(minQty, maxCsms, true));
                    return;
                }

                if (method == "POST" && path == "/api/step1/fetch")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string user = GetStr(body, "username").Trim();
                    string pass = GetStr(body, "password");
                    string prod = GetStr(body, "product").Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(prod)) prod = "computer";
                    int minQty = ParseObjInt(body, "minQty", 1);
                    int maxCsms = ParseObjInt(body, "maxCsms", 0);

                    HandleStep1Fetch(user, pass, prod);
                    WriteJson(ctx.Response, 200, BuildStateObject(minQty, maxCsms, true));
                    return;
                }

                if (method == "POST" && path == "/api/step1/signout")
                {
                    lock (stateLock)
                    {
                        sessionToken = null;
                        sessionUser = null;
                        cachedP1Output = new List<Dictionary<string, object>>();
                        cachedLastCalcAt = null;
                        cachedLastCalcText = "—";
                    }
                    WriteJson(ctx.Response, 200, BuildStateObject(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step2/check")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string websUser = GetStr(body, "websUser").Trim();
                    string websPass = GetStr(body, "websPass");
                    string dateStr = GetStr(body, "date").Trim();
                    StartStep2Check(websUser, websPass, dateStr);
                    Dictionary<string, object> okRes = new Dictionary<string, object>();
                    okRes["ok"] = true;
                    WriteJson(ctx.Response, 200, okRes);
                    return;
                }

                if (method == "GET" && path == "/api/step2/status")
                {
                    int minQty = ParseQueryInt(ctx.Request.QueryString["minQty"], 1);
                    int maxCsms = ParseQueryInt(ctx.Request.QueryString["maxCsms"], 0);
                    bool includeRows = ParseQueryInt(ctx.Request.QueryString["withRows"], 1) == 1;
                    WriteJson(ctx.Response, 200, BuildStateObject(minQty, maxCsms, includeRows));
                    return;
                }

                if (method == "POST" && path == "/api/step2/cancel")
                {
                    lock (stateLock)
                    {
                        if (websCts != null) websCts.Cancel();
                    }
                    Dictionary<string, object> okRes = new Dictionary<string, object>();
                    okRes["ok"] = true;
                    WriteJson(ctx.Response, 200, okRes);
                    return;
                }

                if (method == "POST" && path == "/api/step2/signout")
                {
                    websClient.SignOut();
                    lock (stateLock)
                    {
                        stockBySpareCode.Clear();
                        websMessage = "Signed out from WEBS.";
                        websError = "";
                    }
                    WriteJson(ctx.Response, 200, BuildStateObject(1, 0, true));
                    return;
                }

                if (method == "GET" && path == "/api/export-csv")
                {
                    bool showInter = ParseQueryInt(ctx.Request.QueryString["showInter"], 1) == 1;
                    bool showCanBe = ParseQueryInt(ctx.Request.QueryString["showCanBe"], 1) == 1;
                    int minQty = ParseQueryInt(ctx.Request.QueryString["minQty"], 1);
                    int maxCsms = ParseQueryInt(ctx.Request.QueryString["maxCsms"], 0);
                    string q = (ctx.Request.QueryString["q"] ?? "").Trim();

                    List<InterTransferRow> exportRows = BuildFilteredRows(showInter, showCanBe, minQty, maxCsms, q);
                    string csv = InterTransferProcessor.BuildCsv(exportRows);
                    string prodLabel;
                    lock (stateLock) { prodLabel = (currentProduct ?? "computer").ToUpperInvariant(); }

                    byte[] bom = new byte[] { 0xEF, 0xBB, 0xBF };
                    byte[] payload = Encoding.UTF8.GetBytes(csv);
                    byte[] full = new byte[bom.Length + payload.Length];
                    Buffer.BlockCopy(bom, 0, full, 0, bom.Length);
                    Buffer.BlockCopy(payload, 0, full, bom.Length, payload.Length);

                    string fileName = string.Format(CultureInfo.InvariantCulture, "InterTransfer_{0}_{1}.csv", prodLabel, DateTime.Now.ToString("yyyyMMdd_HHmm"));
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/csv; charset=utf-8";
                    ctx.Response.AddHeader("Content-Disposition", "attachment; filename=\"" + fileName + "\"");
                    ctx.Response.ContentLength64 = full.Length;
                    ctx.Response.OutputStream.Write(full, 0, full.Length);
                    ctx.Response.OutputStream.Close();
                    return;
                }

                if (method == "POST" && path == "/api/shutdown")
                {
                    Dictionary<string, object> okRes = new Dictionary<string, object>();
                    okRes["ok"] = true;
                    WriteJson(ctx.Response, 200, okRes);
                    shutdownRequested = true;
                    return;
                }

                if (method == "GET" && path == "/api/step3/groups")
                {
                    int minQty = ParseQueryInt(ctx.Request.QueryString["minQty"], 1);
                    int maxCsms = ParseQueryInt(ctx.Request.QueryString["maxCsms"], 0);
                    WriteJson(ctx.Response, 200, BuildStep3State(minQty, maxCsms, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/import-contacts")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string fileName = BodyString(body, "fileName");
                    string b64 = BodyString(body, "base64");
                    byte[] bytes = Convert.FromBase64String(b64);
                    ImportStep3Contacts(fileName, bytes);
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/remap-columns")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    lock (stateLock)
                    {
                        step3CsmCol = BodyString(body, "csmCol");
                        step3NameCol = BodyString(body, "nameCol");
                        step3PhoneCol = BodyString(body, "phoneCol");
                        step3Contacts = StoreOfficerDirectory.BuildContactMap(step3Headers, step3RawRows, step3CsmCol, step3NameCol, step3PhoneCol);
                        step3GroupsByCsm.Clear();
                    }
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/update-group")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string key = BodyString(body, "canonicalKey");
                    lock (stateLock)
                    {
                        CsmPhysicalCheckGroup grp;
                        if (step3GroupsByCsm.TryGetValue(key, out grp))
                        {
                            if (body.ContainsKey("selected")) grp.Selected = Convert.ToBoolean(body["selected"], CultureInfo.InvariantCulture);
                            if (body.ContainsKey("replyStatus")) grp.ReplyStatus = BodyString(body, "replyStatus");
                            if (body.ContainsKey("message")) grp.Message = BodyString(body, "message");
                            if (body.ContainsKey("phone"))
                            {
                                grp.Phone = BodyString(body, "phone");
                                grp.WaPhone = StoreOfficerDirectory.NormalizePhoneForWhatsApp(grp.Phone);
                            }
                            if (body.ContainsKey("officerName")) grp.OfficerName = BodyString(body, "officerName");
                        }
                    }
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, false));
                    return;
                }

                if (method == "POST" && path == "/api/step3/update-part")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string key = BodyString(body, "canonicalKey");
                    string spareCode = BodyString(body, "spareCode");
                    string updatedMsg = "";
                    lock (stateLock)
                    {
                        CsmPhysicalCheckGroup grp;
                        if (step3GroupsByCsm.TryGetValue(key, out grp) && grp.Parts != null)
                        {
                            bool anySelected = false;
                            bool selChanged = body.ContainsKey("selected");
                            for (int i = 0; i < grp.Parts.Count; i++)
                            {
                                Step3PartItem pt = grp.Parts[i];
                                if (string.Equals(pt.SpareCode, spareCode, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (selChanged) pt.Selected = Convert.ToBoolean(body["selected"], CultureInfo.InvariantCulture);
                                    if (body.ContainsKey("physicalAvailQty"))
                                    {
                                        pt.PhysicalAvailQty = BodyString(body, "physicalAvailQty");
                                        savedPhysicalQtyByKey[key + "|" + (pt.SpareCode ?? "")] = pt.PhysicalAvailQty ?? "pending";
                                    }
                                    if (body.ContainsKey("rowStatus")) pt.RowStatus = BodyString(body, "rowStatus");
                                }
                                if (pt.Selected) anySelected = true;
                            }
                            grp.Selected = anySelected;
                            if (selChanged) grp.Message = Step3Aggregator.BuildBengaliSms(grp);
                            updatedMsg = grp.Message ?? "";
                        }
                    }
                    Dictionary<string, object> partResp = BuildStep3State(1, 0, false);
                    partResp["updatedMessage"] = updatedMsg;
                    WriteJson(ctx.Response, 200, partResp);
                    return;
                }

                if (method == "POST" && path == "/api/step3/toggle-csm-parts")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string key = BodyString(body, "canonicalKey");
                    bool sel = !body.ContainsKey("selected") || Convert.ToBoolean(body["selected"], CultureInfo.InvariantCulture);
                    string updatedMsg = "";
                    lock (stateLock)
                    {
                        CsmPhysicalCheckGroup grp;
                        if (step3GroupsByCsm.TryGetValue(key, out grp))
                        {
                            grp.Selected = sel;
                            if (grp.Parts != null)
                            {
                                for (int i = 0; i < grp.Parts.Count; i++)
                                {
                                    grp.Parts[i].Selected = sel;
                                }
                            }
                            grp.Message = Step3Aggregator.BuildBengaliSms(grp);
                            updatedMsg = grp.Message ?? "";
                        }
                    }
                    Dictionary<string, object> togResp = BuildStep3State(1, 0, false);
                    togResp["updatedMessage"] = updatedMsg;
                    WriteJson(ctx.Response, 200, togResp);
                    return;
                }

                if (method == "POST" && path == "/api/step3/send-one")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string key = BodyString(body, "canonicalKey");
                    bool autoEnter = body.ContainsKey("autoEnter") && Convert.ToBoolean(body["autoEnter"], CultureInfo.InvariantCulture);
                    int loadWaitSec = body.ContainsKey("loadWaitSec") ? Convert.ToInt32(body["loadWaitSec"], CultureInfo.InvariantCulture) : 5;
                    CsmPhysicalCheckGroup grp = null;
                    lock (stateLock)
                    {
                        step3GroupsByCsm.TryGetValue(key, out grp);
                    }
                    if (grp == null || string.IsNullOrEmpty(grp.WaPhone))
                    {
                        throw new Exception("Valid WhatsApp mobile number not found for this CSM.");
                    }
                    if (string.IsNullOrWhiteSpace(grp.Message))
                    {
                        throw new Exception("No parts selected to send for this CSM.");
                    }
                    WhatsAppBulkEngine.OpenAndSend(grp.WaPhone, grp.Message, autoEnter, Math.Max(1, loadWaitSec) * 1000);
                    lock (stateLock)
                    {
                        string stText = autoEnter ? "Sent" : "Opened";
                        grp.SendStatus = stText;
                        grp.SentAt = DateTime.Now;
                        if (grp.Parts != null)
                        {
                            for (int i = 0; i < grp.Parts.Count; i++)
                            {
                                grp.Parts[i].RowStatus = stText;
                            }
                        }
                    }
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/bulk-start")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    bool autoEnter = !body.ContainsKey("autoEnter") || Convert.ToBoolean(body["autoEnter"], CultureInfo.InvariantCulture);
                    int loadWaitSec = body.ContainsKey("loadWaitSec") ? Convert.ToInt32(body["loadWaitSec"], CultureInfo.InvariantCulture) : 5;
                    int gapSec = body.ContainsKey("gapSec") ? Convert.ToInt32(body["gapSec"], CultureInfo.InvariantCulture) : 6;
                    StartStep3BulkSend(autoEnter, Math.Max(1, loadWaitSec), Math.Max(2, gapSec));
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/bulk-stop")
                {
                    lock (stateLock)
                    {
                        if (step3Cts != null) step3Cts.Cancel();
                        step3StatusMsg = "Stopping...";
                    }
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/clear-contacts")
                {
                    lock (stateLock)
                    {
                        step3FileName = "";
                        step3Headers.Clear();
                        step3RawRows.Clear();
                        step3Contacts.Clear();
                        step3CsmCol = "";
                        step3NameCol = "";
                        step3PhoneCol = "";
                        step3GroupsByCsm.Clear();
                    }
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/select-all")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    bool sel = !body.ContainsKey("selected") || Convert.ToBoolean(body["selected"], CultureInfo.InvariantCulture);
                    lock (stateLock)
                    {
                        foreach (CsmPhysicalCheckGroup g in step3GroupsByCsm.Values)
                        {
                            g.Selected = sel;
                            if (g.Parts != null)
                            {
                                for (int i = 0; i < g.Parts.Count; i++)
                                {
                                    g.Parts[i].Selected = sel;
                                }
                            }
                            g.Message = Step3Aggregator.BuildBengaliSms(g);
                        }
                    }
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/receiver-open")
                {
                    step3RxHost.ShowWindow();
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, false));
                    return;
                }

                if (method == "POST" && path == "/api/step3/receiver-start")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string fromStr = BodyString(body, "from");
                    string toStr = BodyString(body, "to");
                    bool userEditedFrom = body.ContainsKey("userEditedFrom") && Convert.ToBoolean(body["userEditedFrom"], CultureInfo.InvariantCulture);
                    bool userEditedTo = body.ContainsKey("userEditedTo") && Convert.ToBoolean(body["userEditedTo"], CultureInfo.InvariantCulture);
                    bool onlyIncoming = !body.ContainsKey("onlyIncoming") || Convert.ToBoolean(body["onlyIncoming"], CultureInfo.InvariantCulture);
                    string singleKey = BodyString(body, "canonicalKey");
                    StartStep3ReplyCapture(fromStr, toStr, userEditedFrom, userEditedTo, onlyIncoming, singleKey);
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, true));
                    return;
                }

                if (method == "POST" && path == "/api/step3/receiver-stop")
                {
                    lock (stateLock)
                    {
                        if (step3RxCts != null) step3RxCts.Cancel();
                        step3RxStatusMsg = "Stopping capture...";
                    }
                    WriteJson(ctx.Response, 200, BuildStep3State(1, 0, false));
                    return;
                }

                if (method == "GET" && path == "/api/step3/replies-csv")
                {
                    string csv = BuildStep3RepliesCsv();
                    byte[] bytes = Encoding.UTF8.GetBytes(csv);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/csv; charset=utf-8";
                    ctx.Response.AddHeader("Content-Disposition", "attachment; filename=\"Step3_WhatsApp_Replies.csv\"");
                    ctx.Response.ContentLength64 = bytes.Length;
                    ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    ctx.Response.OutputStream.Close();
                    return;
                }

                if (method == "GET" && path == "/api/updates/state")
                {
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = true;
                    lock (stateLock)
                    {
                        resp["updateState"] = BuildUpdateStateObj();
                    }
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                if (method == "GET" && path == "/api/updates/scan")
                {
                    string manifestPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "update_manifest.json");
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = true;
                    if (File.Exists(manifestPath))
                    {
                        string raw = File.ReadAllText(manifestPath, Encoding.UTF8);
                        JavaScriptSerializer js = new JavaScriptSerializer();
                        js.MaxJsonLength = int.MaxValue;
                        object manifestObj = js.DeserializeObject(raw);
                        resp["found"] = true;
                        resp["manifest"] = manifestObj;
                    }
                    else
                    {
                        resp["found"] = false;
                    }
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                if (method == "POST" && path == "/api/updates/install")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    Dictionary<string, object> manifest = body.ContainsKey("manifest") ? (body["manifest"] as Dictionary<string, object>) : body;
                    if (manifest == null) throw new Exception("Invalid update manifest.");
                    InstallUpdateManifest(manifest);
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = true;
                    lock (stateLock) { resp["updateState"] = BuildUpdateStateObj(); }
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                if (method == "POST" && path == "/api/updates/delete")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string ver = BodyString(body, "version");
                    DeleteInstalledUpdate(ver);
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = true;
                    lock (stateLock) { resp["updateState"] = BuildUpdateStateObj(); }
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                if (method == "GET" && path == "/api/updates/github-check")
                {
                    Dictionary<string, object> resp = CheckGitHubUpdate();
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                if (method == "POST" && path == "/api/updates/github-install-exe")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    string exeUrl = BodyString(body, "exeUrl");
                    string commitSha = BodyString(body, "commitSha");
                    string ver = BodyString(body, "version");
                    Dictionary<string, object> resp = InstallGitHubExeAndRestart(exeUrl, commitSha, ver);
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                if (method == "POST" && path == "/api/state/save")
                {
                    Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                    lock (stateLock)
                    {
                        if (body.ContainsKey("columnLayout") && body["columnLayout"] is ArrayList)
                        {
                            ArrayList arr = (ArrayList)body["columnLayout"];
                            savedColumnLayout = new List<Dictionary<string, object>>();
                            for (int i = 0; i < arr.Count; i++)
                            {
                                Dictionary<string, object> colObj = arr[i] as Dictionary<string, object>;
                                if (colObj != null) savedColumnLayout.Add(colObj);
                            }
                        }
                        SaveUpdateState();
                    }
                    Dictionary<string, object> resp = new Dictionary<string, object>();
                    resp["ok"] = true;
                    resp["savedAt"] = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                WriteText(ctx.Response, 404, "text/plain", "Not found");
            }
            catch (Exception ex)
            {
                try
                {
                    Dictionary<string, object> errObj = new Dictionary<string, object>();
                    errObj["ok"] = false;
                    errObj["error"] = ex.Message;
                    WriteJson(ctx.Response, 400, errObj);
                }
                catch { }
            }
        }

        private void HandleStep1Fetch(string user, string pass, string prod)
        {
            string token;
            string existingUser;
            lock (stateLock)
            {
                token = sessionToken;
                existingUser = sessionUser;
            }

            if (string.IsNullOrEmpty(token) || (!string.IsNullOrEmpty(user) && !string.Equals(existingUser, user, StringComparison.OrdinalIgnoreCase)))
            {
                if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                {
                    throw new InvalidOperationException("Enter both CSM Login ID and Password.");
                }
                SomLoginResult login = apiClient.Login(user, pass, prod);
                token = login.Token;
                existingUser = string.IsNullOrEmpty(login.Username) ? user : login.Username;
            }

            PartsPendingPayload payload;
            try
            {
                payload = apiClient.FetchPartsPendingSnapshot(token, prod, null);
            }
            catch (SomAuthException)
            {
                if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
                {
                    lock (stateLock) { sessionToken = null; }
                    throw;
                }
                SomLoginResult relogin = apiClient.Login(user, pass, prod);
                token = relogin.Token;
                existingUser = string.IsNullOrEmpty(relogin.Username) ? user : relogin.Username;
                payload = apiClient.FetchPartsPendingSnapshot(token, prod, null);
            }

            lock (stateLock)
            {
                sessionToken = token;
                sessionUser = existingUser;
                currentProduct = prod;
                cachedP1Output = payload.P1Output ?? new List<Dictionary<string, object>>();
                cachedLastCalcAt = payload.LastCalculatedAt;
                cachedLastCalcText = payload.LastCalculatedText ?? "—";
            }
        }

        private void StartStep2Check(string websUser, string websPass, string dateStr)
        {
            List<string> uniqueCodes = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (stateLock)
            {
                if (websBusy)
                {
                    throw new InvalidOperationException("WEBS stock check is already running.");
                }
                List<InterTransferRow> allMatched = InterTransferProcessor.ExtractInterTransferRows(cachedP1Output, cachedLastCalcAt, true, true);
                for (int i = 0; i < allMatched.Count; i++)
                {
                    string c = (allMatched[i].SpareCode ?? "").Trim();
                    if (!string.IsNullOrEmpty(c) && seen.Add(c))
                    {
                        uniqueCodes.Add(c);
                    }
                }
            }

            if (uniqueCodes.Count == 0)
            {
                throw new InvalidOperationException("Fetch Step 1 rows first before checking WEBS stock.");
            }

            if (!websClient.IsSignedIn || (!string.IsNullOrEmpty(websUser) && !string.Equals(websClient.SignedInUser, websUser, StringComparison.OrdinalIgnoreCase)))
            {
                if (string.IsNullOrEmpty(websUser) || string.IsNullOrEmpty(websPass))
                {
                    throw new InvalidOperationException("Enter both WEBS ID and HRMS Password.");
                }
            }

            DateTime reportDate;
            if (!InterTransferProcessor.TryParseDate(dateStr, out reportDate))
            {
                throw new InvalidOperationException("Invalid WEBS Date. Use YYYY-MM-DD or dd/MM/yyyy.");
            }

            CancellationTokenSource cts = new CancellationTokenSource();
            lock (stateLock)
            {
                websCts = cts;
                websBusy = true;
                websDone = 0;
                websTotal = uniqueCodes.Count;
                websError = "";
                websMessage = "Signing in to WEBS...";
                stockBySpareCode.Clear();
            }

            Task.Run(delegate
            {
                try
                {
                    CancellationToken ct = cts.Token;
                    if (!websClient.IsSignedIn || (!string.IsNullOrEmpty(websUser) && !string.Equals(websClient.SignedInUser, websUser, StringComparison.OrdinalIgnoreCase)))
                    {
                        websClient.Login(websUser, websPass);
                    }

                    Dictionary<string, string> itemIdMap;
                    try
                    {
                        itemIdMap = websClient.FetchOnhandItemIdMap(reportDate, delegate(string msg)
                        {
                            lock (stateLock) { websMessage = msg; }
                        }, ct);
                    }
                    catch (WebsAuthException)
                    {
                        if (string.IsNullOrEmpty(websUser) || string.IsNullOrEmpty(websPass)) throw;
                        lock (stateLock) { websMessage = "WEBS session expired. Re-signing in..."; }
                        websClient.Login(websUser, websPass);
                        itemIdMap = websClient.FetchOnhandItemIdMap(reportDate, delegate(string msg)
                        {
                            lock (stateLock) { websMessage = msg; }
                        }, ct);
                    }

                    using (SemaphoreSlim sem = new SemaphoreSlim(3, 3))
                    {
                        List<Task> tasks = new List<Task>();
                        for (int idx = 0; idx < uniqueCodes.Count; idx++)
                        {
                            string code = uniqueCodes[idx];
                            tasks.Add(Task.Run(delegate
                            {
                                sem.Wait(ct);
                                try
                                {
                                    ct.ThrowIfCancellationRequested();
                                    string itemId;
                                    itemIdMap.TryGetValue(code.ToUpperInvariant(), out itemId);

                                    SpareStockResult r;
                                    try
                                    {
                                        r = websClient.FetchSpareStock(code, itemId, ct);
                                    }
                                    catch (WebsAuthException) { throw; }
                                    catch (OperationCanceledException) { throw; }
                                    catch (Exception ex)
                                    {
                                        r = new SpareStockResult();
                                        r.SpareCode = code;
                                        r.ItemId = itemId;
                                        r.FoundInOnhand = !string.IsNullOrEmpty(itemId);
                                        r.Entries = new List<WebsStockEntry>();
                                        r.ErrorMessage = ex.Message;
                                    }

                                    lock (stateLock)
                                    {
                                        stockBySpareCode[code] = r;
                                        websDone++;
                                        websMessage = string.Format(CultureInfo.InvariantCulture, "Checked {0} / {1} ({2})...", websDone, websTotal, code);
                                    }
                                }
                                finally
                                {
                                    sem.Release();
                                }
                            }, ct));
                        }
                        Task.WaitAll(tasks.ToArray());
                    }

                    lock (stateLock)
                    {
                        websMessage = string.Format(CultureInfo.InvariantCulture, "Done · Checked {0} unique spare codes.", uniqueCodes.Count);
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (stateLock) { websMessage = "WEBS lookup cancelled."; }
                }
                catch (AggregateException agg)
                {
                    AggregateException flat = agg.Flatten();
                    Exception first = flat.InnerExceptions.Count > 0 ? flat.InnerExceptions[0] : agg;
                    lock (stateLock)
                    {
                        if (first is OperationCanceledException)
                        {
                            websMessage = "WEBS lookup cancelled.";
                        }
                        else
                        {
                            if (first is WebsAuthException) websClient.SignOut();
                            websError = first.Message;
                            websMessage = "WEBS Error: " + first.Message;
                        }
                    }
                }
                catch (Exception ex)
                {
                    lock (stateLock)
                    {
                        if (ex is WebsAuthException) websClient.SignOut();
                        websError = ex.Message;
                        websMessage = "WEBS Error: " + ex.Message;
                    }
                }
                finally
                {
                    lock (stateLock)
                    {
                        websBusy = false;
                        if (websCts != null)
                        {
                            websCts.Dispose();
                            websCts = null;
                        }
                    }
                }
            });
        }

        private List<InterTransferRow> BuildFilteredRows(bool showInter, bool showCanBe, int minQty, int maxCsms, string q)
        {
            List<InterTransferRow> filtered;
            Dictionary<string, SpareStockResult> stockSnap;

            lock (stateLock)
            {
                filtered = InterTransferProcessor.ExtractInterTransferRows(cachedP1Output, cachedLastCalcAt, showInter, showCanBe);
                stockSnap = new Dictionary<string, SpareStockResult>(stockBySpareCode, StringComparer.OrdinalIgnoreCase);
            }

            List<InterTransferRow> outList = new List<InterTransferRow>();
            int sl = 0;
            for (int i = 0; i < filtered.Count; i++)
            {
                InterTransferRow r = filtered[i];
                SpareStockResult stock = null;
                if (!string.IsNullOrEmpty(r.SpareCode))
                {
                    stockSnap.TryGetValue(r.SpareCode.Trim(), out stock);
                }
                List<WebsStockEntry> avail;
                r.AvailableCsms = InterTransferProcessor.FormatAvailableCsms(stock, r.ServiceCenter, minQty, maxCsms, out avail);
                r.AvailableEntries = avail;

                if (!string.IsNullOrEmpty(q))
                {
                    bool hit = ContainsCI(r.ServiceCenter, q) || ContainsCI(r.ServiceNo, q) ||
                               ContainsCI(r.CustomerName, q) || ContainsCI(r.PartsName, q) ||
                               ContainsCI(r.SpareCode, q) || ContainsCI(r.Instruction, q) ||
                               ContainsCI(r.MatchType, q) || ContainsCI(r.AvailableCsms, q);
                    if (!hit) continue;
                }

                sl++;
                r.SL = sl;
                outList.Add(r);
            }
            return outList;
        }

        internal Dictionary<string, object> BuildStateObject(int minQty, int maxCsms, bool includeRows)
        {
            Dictionary<string, object> res = new Dictionary<string, object>();
            res["ok"] = true;

            lock (stateLock)
            {
                res["signedIn"] = !string.IsNullOrEmpty(sessionToken);
                res["user"] = sessionUser ?? "";
                res["product"] = (currentProduct ?? "computer").ToUpperInvariant();
                res["lastCalcText"] = cachedLastCalcText ?? "—";
                res["totalPending"] = cachedP1Output.Count;
                res["websSignedIn"] = websClient.IsSignedIn;
                res["websUser"] = websClient.SignedInUser ?? "";
                res["websBusy"] = websBusy;
                res["websDone"] = websDone;
                res["websTotal"] = websTotal;
                res["websMessage"] = websMessage ?? "";
                res["websError"] = websError ?? "";

                List<InterTransferRow> all = InterTransferProcessor.ExtractInterTransferRows(cachedP1Output, cachedLastCalcAt, true, true);
                int totalInter = 0;
                int totalCanBe = 0;
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].MatchType == InterTransferProcessor.PrimaryInterLabel) totalInter++;
                    else totalCanBe++;
                }
                res["totalInter"] = totalInter;
                res["totalCanBe"] = totalCanBe;
                res["updateState"] = BuildUpdateStateObj();

                if (includeRows)
                {
                    List<Dictionary<string, object>> rowObjs = new List<Dictionary<string, object>>(all.Count);
                    for (int i = 0; i < all.Count; i++)
                    {
                        InterTransferRow r = all[i];
                        SpareStockResult stock = null;
                        if (!string.IsNullOrEmpty(r.SpareCode))
                        {
                            stockBySpareCode.TryGetValue(r.SpareCode.Trim(), out stock);
                        }
                        List<WebsStockEntry> avail;
                        string availTxt = InterTransferProcessor.FormatAvailableCsms(stock, r.ServiceCenter, minQty, maxCsms, out avail);

                        Dictionary<string, object> o = new Dictionary<string, object>();
                        o["sl"] = r.SL;
                        o["matchType"] = r.MatchType;
                        o["center"] = r.ServiceCenter;
                        o["serviceNo"] = r.ServiceNo;
                        o["customer"] = r.CustomerName;
                        o["parts"] = r.PartsName;
                        o["spareCode"] = r.SpareCode;
                        o["srDur"] = r.SrDuration.HasValue ? (object)r.SrDuration.Value : null;
                        o["ppDur"] = r.PpDuration.HasValue ? (object)r.PpDuration.Value : null;
                        o["cs"] = r.Cs.HasValue ? (object)r.Cs.Value : null;
                        o["rm"] = r.Rm.HasValue ? (object)r.Rm.Value : null;
                        o["ns"] = r.Ns.HasValue ? (object)r.Ns.Value : null;
                        o["sstock"] = r.SafetyStock.HasValue ? (object)r.SafetyStock.Value : null;
                        o["instruction"] = r.Instruction;
                        o["availableCsms"] = availTxt;
                        o["physicalQty"] = BuildPlanningPhysicalQtySummary(r.SpareCode);
                        rowObjs.Add(o);
                    }
                    res["rows"] = rowObjs;
                }
            }

            return res;
        }

        private void ImportStep3Contacts(string fileName, byte[] data)
        {
            List<string> headers;
            List<Dictionary<string, string>> rows;
            StoreOfficerDirectory.ParseFileBytes(fileName, data, out headers, out rows);
            string csmCol = StoreOfficerDirectory.DetectColumn(headers, new string[] { "sub team", "point name", "csm", "service center", "center", "point", "dcsm" }, 0);
            string nameCol = StoreOfficerDirectory.DetectColumn(headers, new string[] { "emp name", "branch manager", "officer", "store officer", "manager", "name" }, Math.Min(1, Math.Max(0, headers.Count - 1)));
            string phoneCol = StoreOfficerDirectory.DetectColumn(headers, new string[] { "mobile", "mobile number", "phone", "whatsapp", "number" }, Math.Min(2, Math.Max(0, headers.Count - 1)));

            lock (stateLock)
            {
                step3FileName = fileName ?? "";
                step3Headers = headers;
                step3RawRows = rows;
                step3CsmCol = csmCol;
                step3NameCol = nameCol;
                step3PhoneCol = phoneCol;
                step3Contacts = StoreOfficerDirectory.BuildContactMap(headers, rows, csmCol, nameCol, phoneCol);
                step3GroupsByCsm.Clear();
                step3StatusMsg = "Loaded " + step3Contacts.Count.ToString(CultureInfo.InvariantCulture) + " CSMs from " + step3FileName;
            }
        }

        private void TryAutoLoadDefaultContacts()
        {
            lock (stateLock)
            {
                if (step3AutoLoaded || step3Contacts.Count > 0) return;
                step3AutoLoaded = true;
            }
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] defaultFiles = new string[] { "SP Inventory Empl.xlsx", "Bm Mobile no,,.xlsx" };
                string candidate = "";
                for (int i = 0; i < defaultFiles.Length; i++)
                {
                    string p1 = Path.Combine(baseDir, defaultFiles[i]);
                    string p2 = Path.Combine(Directory.GetCurrentDirectory(), defaultFiles[i]);
                    if (File.Exists(p1)) { candidate = p1; break; }
                    if (File.Exists(p2)) { candidate = p2; break; }
                }
                if (!string.IsNullOrEmpty(candidate))
                {
                    ImportStep3Contacts(Path.GetFileName(candidate), File.ReadAllBytes(candidate));
                }
            }
            catch { }
        }

        private Dictionary<string, object> BuildStep3State(int minQty, int maxCsms, bool includeGroups)
        {
            TryAutoLoadDefaultContacts();
            Dictionary<string, object> res = new Dictionary<string, object>();
            lock (stateLock)
            {
                res["ok"] = true;
                res["fileName"] = step3FileName ?? "";
                res["contactsCount"] = step3Contacts.Count;
                res["headers"] = step3Headers;
                res["csmCol"] = step3CsmCol ?? "";
                res["nameCol"] = step3NameCol ?? "";
                res["phoneCol"] = step3PhoneCol ?? "";
                res["busy"] = step3Busy;
                res["statusMsg"] = step3StatusMsg ?? "Ready";
                res["rxBusy"] = step3RxBusy;
                res["rxStatusMsg"] = step3RxStatusMsg ?? "Ready";
                res["rxLogs"] = new List<string>(step3RxLogs);
                res["updateState"] = BuildUpdateStateObj();

                DateTime? earliestSent = null;
                foreach (CsmPhysicalCheckGroup sg in step3GroupsByCsm.Values)
                {
                    if (sg.SentAt.HasValue && (!earliestSent.HasValue || sg.SentAt.Value < earliestSent.Value))
                    {
                        earliestSent = sg.SentAt.Value;
                    }
                }
                res["firstSentAt"] = earliestSent.HasValue
                    ? earliestSent.Value.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture)
                    : "";

                if (includeGroups)
                {
                    List<InterTransferRow> all = InterTransferProcessor.ExtractInterTransferRows(cachedP1Output, cachedLastCalcAt, true, true);
                    for (int i = 0; i < all.Count; i++)
                    {
                        SpareStockResult stock;
                        if (stockBySpareCode.TryGetValue(all[i].SpareCode, out stock) && stock != null)
                        {
                            all[i].AvailableEntries = stock.Entries;
                        }
                    }
                    List<CsmPhysicalCheckGroup> fresh = Step3Aggregator.BuildGroups(all, step3Contacts, minQty, maxCsms);
                    List<Dictionary<string, object>> grpList = new List<Dictionary<string, object>>(fresh.Count);
                    for (int i = 0; i < fresh.Count; i++)
                    {
                        CsmPhysicalCheckGroup g = fresh[i];
                        CsmPhysicalCheckGroup existing;
                        if (step3GroupsByCsm.TryGetValue(g.RecipientKey, out existing))
                        {
                            g.Selected = existing.Selected;
                            g.SendStatus = existing.SendStatus;
                            g.ReplyStatus = existing.ReplyStatus;
                            g.SentAt = existing.SentAt;
                            if (existing.CapturedReplies != null) g.CapturedReplies = existing.CapturedReplies;
                            if (!string.IsNullOrWhiteSpace(existing.Phone))
                            {
                                g.Phone = existing.Phone;
                                g.WaPhone = existing.WaPhone;
                            }
                            if (!string.IsNullOrWhiteSpace(existing.OfficerName)) g.OfficerName = existing.OfficerName;
                            if (!string.IsNullOrWhiteSpace(existing.Message)) g.Message = existing.Message;
                            if (existing.Parts != null && g.Parts != null)
                            {
                                bool anyPtSel = false;
                                for (int p = 0; p < g.Parts.Count; p++)
                                {
                                    Step3PartItem curPt = g.Parts[p];
                                    for (int ep = 0; ep < existing.Parts.Count; ep++)
                                    {
                                        Step3PartItem oldPt = existing.Parts[ep];
                                        if (string.Equals(curPt.SpareCode, oldPt.SpareCode, StringComparison.OrdinalIgnoreCase))
                                        {
                                            curPt.Selected = oldPt.Selected;
                                            curPt.RowStatus = string.IsNullOrEmpty(oldPt.RowStatus) ? "Pending" : oldPt.RowStatus;
                                            curPt.PhysicalAvailQty = string.IsNullOrEmpty(oldPt.PhysicalAvailQty) ? "pending" : oldPt.PhysicalAvailQty;
                                            if (oldPt.CapturedReplies != null) curPt.CapturedReplies = oldPt.CapturedReplies;
                                            break;
                                        }
                                    }
                                    if (curPt.Selected) anyPtSel = true;
                                }
                                g.Selected = anyPtSel;
                            }
                        }
                        if (g.Parts != null)
                        {
                            for (int p = 0; p < g.Parts.Count; p++)
                            {
                                Step3PartItem ptLoad = g.Parts[p];
                                string savedVal;
                                if ((string.IsNullOrEmpty(ptLoad.PhysicalAvailQty) || ptLoad.PhysicalAvailQty == "pending") &&
                                    savedPhysicalQtyByKey.TryGetValue(g.RecipientKey + "|" + (ptLoad.SpareCode ?? ""), out savedVal) &&
                                    !string.IsNullOrEmpty(savedVal))
                                {
                                    ptLoad.PhysicalAvailQty = savedVal;
                                }
                            }
                        }
                        if (g.CapturedReplies == null) g.CapturedReplies = new List<Step3CapturedReply>();
                        step3GroupsByCsm[g.RecipientKey] = g;

                        Dictionary<string, object> go = new Dictionary<string, object>();
                        go["canonicalKey"] = g.RecipientKey;
                        go["csmDisplay"] = g.CsmDisplay;
                        go["officerName"] = g.OfficerName ?? "";
                        go["phone"] = g.Phone ?? "";
                        go["waPhone"] = g.WaPhone ?? "";
                        go["selected"] = g.Selected;
                        go["sendStatus"] = g.SendStatus ?? "Pending";
                        go["replyStatus"] = g.ReplyStatus ?? "Pending";
                        go["message"] = g.Message ?? "";
                        go["sentAt"] = g.SentAt.HasValue ? g.SentAt.Value.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture) : "";
                        go["sentAtDisplay"] = g.SentAt.HasValue ? g.SentAt.Value.ToString("HH:mm", CultureInfo.InvariantCulture) : "";

                        List<Dictionary<string, object>> repArr = new List<Dictionary<string, object>>(g.CapturedReplies.Count);
                        for (int rIdx = 0; rIdx < g.CapturedReplies.Count; rIdx++)
                        {
                            Step3CapturedReply rep = g.CapturedReplies[rIdx];
                            Dictionary<string, object> ro = new Dictionary<string, object>();
                            ro["timestamp"] = rep.TimestampText ?? "";
                            ro["sender"] = rep.Sender ?? "";
                            ro["incoming"] = rep.Incoming;
                            ro["text"] = rep.Text ?? "";
                            repArr.Add(ro);
                        }
                        go["capturedReplies"] = repArr;

                        List<Dictionary<string, object>> partsArr = new List<Dictionary<string, object>>(g.Parts.Count);
                        for (int p = 0; p < g.Parts.Count; p++)
                        {
                            Step3PartItem pt = g.Parts[p];
                            if (pt.CapturedReplies == null) pt.CapturedReplies = new List<Step3CapturedReply>();
                            int totalReqQty = 0;
                            if (pt.DestCounts != null)
                            {
                                foreach (int cnt in pt.DestCounts.Values) totalReqQty += cnt;
                            }
                            if (totalReqQty <= 0) totalReqQty = 1;

                            Dictionary<string, object> po = new Dictionary<string, object>();
                            po["spareCode"] = pt.SpareCode;
                            po["partsName"] = pt.PartsName;
                            po["netQty"] = pt.NetQty;
                            po["totalReqQty"] = totalReqQty;
                            po["destSummary"] = Step3Aggregator.FormatDestCsms(pt.DestCounts);
                            po["selected"] = pt.Selected;
                            po["rowStatus"] = pt.RowStatus ?? "Pending";
                            po["physicalAvailQty"] = pt.PhysicalAvailQty ?? "pending";
                            po["requests"] = string.Join(", ", pt.Requests.ToArray());

                            List<Dictionary<string, object>> ptReps = new List<Dictionary<string, object>>(pt.CapturedReplies.Count);
                            for (int prIdx = 0; prIdx < pt.CapturedReplies.Count; prIdx++)
                            {
                                Step3CapturedReply pr = pt.CapturedReplies[prIdx];
                                Dictionary<string, object> pro = new Dictionary<string, object>();
                                pro["timestamp"] = pr.TimestampText ?? "";
                                pro["sender"] = pr.Sender ?? "";
                                pro["incoming"] = pr.Incoming;
                                pro["text"] = pr.Text ?? "";
                                ptReps.Add(pro);
                            }
                            po["capturedReplies"] = ptReps;
                            partsArr.Add(po);
                        }
                        go["parts"] = partsArr;
                        grpList.Add(go);
                    }
                    res["groups"] = grpList;
                }
            }
            return res;
        }

        private void StartStep3BulkSend(bool autoEnter, int loadWaitSec, int gapSec)
        {
            List<CsmPhysicalCheckGroup> targets = new List<CsmPhysicalCheckGroup>();
            CancellationToken token;
            lock (stateLock)
            {
                if (step3Busy) return;
                step3Busy = true;
                if (step3Cts != null) step3Cts.Dispose();
                step3Cts = new CancellationTokenSource();
                token = step3Cts.Token;
                foreach (CsmPhysicalCheckGroup g in step3GroupsByCsm.Values)
                {
                    bool anyPartSel = false;
                    if (g.Parts != null)
                    {
                        for (int p = 0; p < g.Parts.Count; p++)
                        {
                            if (g.Parts[p].Selected) { anyPartSel = true; break; }
                        }
                    }
                    if (g.Selected || anyPartSel) targets.Add(g);
                }
                step3StatusMsg = "Starting bulk send for " + targets.Count.ToString(CultureInfo.InvariantCulture) + " CSMs...";
            }

            Task.Run(delegate
            {
                int sent = 0;
                int skipped = 0;
                try
                {
                    for (int i = 0; i < targets.Count; i++)
                    {
                        if (token.IsCancellationRequested) break;
                        CsmPhysicalCheckGroup g = targets[i];
                        if (string.IsNullOrEmpty(g.WaPhone) || string.IsNullOrWhiteSpace(g.Message))
                        {
                            skipped++;
                            lock (stateLock) { g.SendStatus = "Skipped"; }
                            continue;
                        }
                        try
                        {
                            lock (stateLock) { step3StatusMsg = "Sending " + (i + 1).ToString(CultureInfo.InvariantCulture) + "/" + targets.Count.ToString(CultureInfo.InvariantCulture) + ": " + g.CsmDisplay; }
                            WhatsAppBulkEngine.OpenAndSend(g.WaPhone, g.Message, autoEnter, loadWaitSec * 1000);
                            sent++;
                            lock (stateLock)
                            {
                                string stText = autoEnter ? "Sent" : "Opened";
                                g.SendStatus = stText;
                                g.SentAt = DateTime.Now;
                                if (g.Parts != null)
                                {
                                    for (int p = 0; p < g.Parts.Count; p++)
                                    {
                                        if (g.Parts[p].Selected) g.Parts[p].RowStatus = stText;
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            skipped++;
                            lock (stateLock) { g.SendStatus = "Error: " + ex.Message; }
                        }
                        if (i < targets.Count - 1 && !token.IsCancellationRequested)
                        {
                            Thread.Sleep(gapSec * 1000);
                        }
                    }
                }
                finally
                {
                    lock (stateLock)
                    {
                        step3Busy = false;
                        step3StatusMsg = token.IsCancellationRequested
                            ? "Stopped. Sent: " + sent.ToString(CultureInfo.InvariantCulture) + ", Skipped: " + skipped.ToString(CultureInfo.InvariantCulture)
                            : "Done! Sent: " + sent.ToString(CultureInfo.InvariantCulture) + ", Skipped: " + skipped.ToString(CultureInfo.InvariantCulture);
                    }
                }
            });
        }

        private void AddRxLog(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + msg;
            lock (stateLock)
            {
                step3RxLogs.Add(line);
                if (step3RxLogs.Count > 60) step3RxLogs.RemoveAt(0);
            }
        }

        private void AppendStep3ReplyCsv(CsmPhysicalCheckGroup g, Step3PartItem pt, Step3CapturedReply rep)
        {
            try
            {
                lock (step3RxLogFileLock)
                {
                    bool writeHeader = !File.Exists(step3RepliesLogPath);
                    using (StreamWriter sw = new StreamWriter(step3RepliesLogPath, true, Encoding.UTF8))
                    {
                        if (writeHeader)
                        {
                            sw.WriteLine("CSM Name,Branch Manager,Mobile Number,Part Name,Spare Code,Destination CSM (QTY),Row Status,Physical Status (Avail. Qty),Sent At,Reply Time,Direction,Sender,Reply Text");
                        }
                        sw.WriteLine(string.Join(",", new string[]
                        {
                            InterTransferProcessor.EscapeCsv(g.CsmDisplay ?? ""),
                            InterTransferProcessor.EscapeCsv(g.OfficerName ?? ""),
                            InterTransferProcessor.EscapeCsv(g.Phone ?? ""),
                            InterTransferProcessor.EscapeCsv(pt != null ? (pt.PartsName ?? "") : ""),
                            InterTransferProcessor.EscapeCsv(pt != null ? (pt.SpareCode ?? "") : ""),
                            InterTransferProcessor.EscapeCsv(pt != null ? Step3Aggregator.FormatDestCsms(pt.DestCounts) : ""),
                            InterTransferProcessor.EscapeCsv(pt != null ? (pt.RowStatus ?? "Pending") : (g.SendStatus ?? "Pending")),
                            InterTransferProcessor.EscapeCsv(pt != null ? (pt.PhysicalAvailQty ?? "pending") : (g.ReplyStatus ?? "Pending")),
                            InterTransferProcessor.EscapeCsv(g.SentAt.HasValue ? g.SentAt.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : ""),
                            InterTransferProcessor.EscapeCsv(rep.TimestampText ?? ""),
                            InterTransferProcessor.EscapeCsv(rep.Incoming ? "Incoming" : "Outgoing"),
                            InterTransferProcessor.EscapeCsv(rep.Sender ?? ""),
                            InterTransferProcessor.EscapeCsv(rep.Text ?? "")
                        }));
                    }
                }
            }
            catch { }
        }

        private string BuildStep3RepliesCsv()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("CSM Name,Branch Manager,Mobile Number,Part Name,Spare Code,Destination CSM (QTY),Row Status,Physical Status (Avail. Qty),Sent At,Reply Time,Direction,Sender,Reply Text");
            lock (stateLock)
            {
                foreach (CsmPhysicalCheckGroup g in step3GroupsByCsm.Values)
                {
                    bool wrotePartRow = false;
                    if (g.Parts != null)
                    {
                        for (int p = 0; p < g.Parts.Count; p++)
                        {
                            Step3PartItem pt = g.Parts[p];
                            if (pt.CapturedReplies == null || pt.CapturedReplies.Count == 0) continue;
                            wrotePartRow = true;
                            for (int i = 0; i < pt.CapturedReplies.Count; i++)
                            {
                                Step3CapturedReply rep = pt.CapturedReplies[i];
                                sb.AppendLine(string.Join(",", new string[]
                                {
                                    InterTransferProcessor.EscapeCsv(g.CsmDisplay ?? ""),
                                    InterTransferProcessor.EscapeCsv(g.OfficerName ?? ""),
                                    InterTransferProcessor.EscapeCsv(g.Phone ?? ""),
                                    InterTransferProcessor.EscapeCsv(pt.PartsName ?? ""),
                                    InterTransferProcessor.EscapeCsv(pt.SpareCode ?? ""),
                                    InterTransferProcessor.EscapeCsv(Step3Aggregator.FormatDestCsms(pt.DestCounts)),
                                    InterTransferProcessor.EscapeCsv(pt.RowStatus ?? "Pending"),
                                    InterTransferProcessor.EscapeCsv(pt.PhysicalAvailQty ?? "pending"),
                                    InterTransferProcessor.EscapeCsv(g.SentAt.HasValue ? g.SentAt.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : ""),
                                    InterTransferProcessor.EscapeCsv(rep.TimestampText ?? ""),
                                    InterTransferProcessor.EscapeCsv(rep.Incoming ? "Incoming" : "Outgoing"),
                                    InterTransferProcessor.EscapeCsv(rep.Sender ?? ""),
                                    InterTransferProcessor.EscapeCsv(rep.Text ?? "")
                                }));
                            }
                        }
                    }
                    if (!wrotePartRow && g.CapturedReplies != null && g.CapturedReplies.Count > 0)
                    {
                        for (int i = 0; i < g.CapturedReplies.Count; i++)
                        {
                            Step3CapturedReply rep = g.CapturedReplies[i];
                            sb.AppendLine(string.Join(",", new string[]
                            {
                                InterTransferProcessor.EscapeCsv(g.CsmDisplay ?? ""),
                                InterTransferProcessor.EscapeCsv(g.OfficerName ?? ""),
                                InterTransferProcessor.EscapeCsv(g.Phone ?? ""),
                                "", "", "",
                                InterTransferProcessor.EscapeCsv(g.SendStatus ?? "Pending"),
                                InterTransferProcessor.EscapeCsv(g.ReplyStatus ?? "Pending"),
                                InterTransferProcessor.EscapeCsv(g.SentAt.HasValue ? g.SentAt.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : ""),
                                InterTransferProcessor.EscapeCsv(rep.TimestampText ?? ""),
                                InterTransferProcessor.EscapeCsv(rep.Incoming ? "Incoming" : "Outgoing"),
                                InterTransferProcessor.EscapeCsv(rep.Sender ?? ""),
                                InterTransferProcessor.EscapeCsv(rep.Text ?? "")
                            }));
                        }
                    }
                }
            }
            return sb.ToString();
        }

        private static DateTime ParseHtmlDateTimeLocal(string raw, DateTime fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            DateTime dt;
            if (DateTime.TryParseExact(raw.Trim(), new string[] { "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm" },
                CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out dt))
            {
                return dt;
            }
            if (DateTime.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out dt))
            {
                return dt;
            }
            return fallback;
        }

        private void StartStep3ReplyCapture(string fromStr, string toStr, bool userEditedFrom, bool userEditedTo, bool onlyIncoming, string singleKey)
        {
            List<CsmPhysicalCheckGroup> targets = new List<CsmPhysicalCheckGroup>();
            bool anySent = false;
            CancellationToken token;

            lock (stateLock)
            {
                if (step3RxBusy) return;
                step3RxBusy = true;
                if (step3RxCts != null) step3RxCts.Dispose();
                step3RxCts = new CancellationTokenSource();
                token = step3RxCts.Token;
                step3RxLogs.Clear();

                if (!string.IsNullOrEmpty(singleKey))
                {
                    CsmPhysicalCheckGroup one;
                    if (step3GroupsByCsm.TryGetValue(singleKey, out one) && one != null)
                    {
                        targets.Add(one);
                        anySent = one.SentAt.HasValue;
                    }
                }
                else
                {
                    foreach (CsmPhysicalCheckGroup g in step3GroupsByCsm.Values)
                    {
                        bool hasCheckedPart = false;
                        if (g.Parts != null)
                        {
                            for (int p = 0; p < g.Parts.Count; p++)
                            {
                                if (g.Parts[p].Selected) { hasCheckedPart = true; break; }
                            }
                        }
                        if (!hasCheckedPart) continue;
                        if (g.SentAt.HasValue)
                        {
                            anySent = true;
                            targets.Add(g);
                        }
                    }
                    if (!anySent)
                    {
                        foreach (CsmPhysicalCheckGroup g in step3GroupsByCsm.Values)
                        {
                            bool hasCheckedPart = false;
                            if (g.Parts != null)
                            {
                                for (int p = 0; p < g.Parts.Count; p++)
                                {
                                    if (g.Parts[p].Selected) { hasCheckedPart = true; break; }
                                }
                            }
                            if (hasCheckedPart && (!string.IsNullOrWhiteSpace(g.WaPhone) || !string.IsNullOrWhiteSpace(g.Phone)))
                            {
                                targets.Add(g);
                            }
                        }
                    }
                    else
                    {
                        targets.Sort(delegate(CsmPhysicalCheckGroup a, CsmPhysicalCheckGroup b)
                        {
                            return a.SentAt.Value.CompareTo(b.SentAt.Value);
                        });
                    }
                }

                step3RxStatusMsg = targets.Count > 0
                    ? "Starting capture for " + targets.Count.ToString(CultureInfo.InvariantCulture) + " CSM(s)..."
                    : "No CSMs with phone numbers to capture.";
            }

            if (targets.Count == 0)
            {
                lock (stateLock) { step3RxBusy = false; }
                AddRxLog("No target CSMs found (select CSMs with valid phone numbers or send messages first).");
                return;
            }

            DateTime fallbackFrom = ParseHtmlDateTimeLocal(fromStr, DateTime.Now.AddHours(-3));
            DateTime fallbackTo = userEditedTo ? ParseHtmlDateTimeLocal(toStr, DateTime.Now) : DateTime.Now;

            AddRxLog(string.Format(CultureInfo.InvariantCulture,
                "Starting capture for {0} CSM(s) | Only Incoming: {1}", targets.Count, onlyIncoming));

            Task.Run(async delegate()
            {
                int searchOk = 0;
                int totalAdded = 0;
                try
                {
                    step3RxHost.ShowWindow();

                    for (int i = 0; i < targets.Count; i++)
                    {
                        if (token.IsCancellationRequested) break;
                        CsmPhysicalCheckGroup g = targets[i];
                        string targetPhone = !string.IsNullOrWhiteSpace(g.WaPhone) ? g.WaPhone : g.Phone;
                        if (string.IsNullOrWhiteSpace(targetPhone))
                        {
                            AddRxLog("Skipped " + g.CsmDisplay + " (no phone).");
                            continue;
                        }

                        DateTime effFrom = (g.SentAt.HasValue && !userEditedFrom) ? g.SentAt.Value : fallbackFrom;
                        DateTime effTo = userEditedTo ? fallbackTo : DateTime.Now;
                        if (effFrom > effTo) effFrom = fallbackFrom;

                        lock (stateLock)
                        {
                            step3RxStatusMsg = string.Format(CultureInfo.InvariantCulture,
                                "Checking {0}/{1}: {2}...", i + 1, targets.Count, g.CsmDisplay);
                        }
                        AddRxLog(string.Format(CultureInfo.InvariantCulture,
                            "Searching {0}/{1}: {2} ({3}) [{4:HH:mm} - {5:HH:mm}]...",
                            i + 1, targets.Count, g.CsmDisplay, targetPhone, effFrom, effTo));

                        Step3CaptureContactResult res = await step3RxHost.CaptureForContactAsync(
                            targetPhone, g.Message ?? "", effFrom, effTo, onlyIncoming, token,
                            delegate(string m) { AddRxLog(m); });

                        if (!res.SearchOk)
                        {
                            AddRxLog(string.Format(CultureInfo.InvariantCulture,
                                "Search {0}/{1} ({2}): Not found ({3}).", i + 1, targets.Count, g.CsmDisplay, res.Reason ?? "NO_RESULTS"));
                            continue;
                        }

                        searchOk++;
                        int addedNow = 0;
                        lock (stateLock)
                        {
                            if (g.CapturedReplies == null) g.CapturedReplies = new List<Step3CapturedReply>();
                            HashSet<string> existingGroupKeys = new HashSet<string>(StringComparer.Ordinal);
                            for (int ex = 0; ex < g.CapturedReplies.Count; ex++)
                            {
                                existingGroupKeys.Add(g.CapturedReplies[ex].DedupKey ?? "");
                            }
                            for (int r = 0; r < res.Replies.Count; r++)
                            {
                                Step3CapturedReply rep = res.Replies[r];
                                if (!existingGroupKeys.Contains(rep.DedupKey ?? ""))
                                {
                                    existingGroupKeys.Add(rep.DedupKey ?? "");
                                    g.CapturedReplies.Add(rep);
                                }
                            }

                            if (g.Parts != null)
                            {
                                bool anyChecked = false;
                                for (int p = 0; p < g.Parts.Count; p++)
                                {
                                    if (g.Parts[p].Selected) { anyChecked = true; break; }
                                }
                                bool applyToAllInSingle = !string.IsNullOrEmpty(singleKey) && !anyChecked;

                                for (int p = 0; p < g.Parts.Count; p++)
                                {
                                    Step3PartItem pt = g.Parts[p];
                                    if (!pt.Selected && !applyToAllInSingle) continue;
                                    if (pt.CapturedReplies == null) pt.CapturedReplies = new List<Step3CapturedReply>();

                                    HashSet<string> ptKeys = new HashSet<string>(StringComparer.Ordinal);
                                    for (int ex = 0; ex < pt.CapturedReplies.Count; ex++)
                                    {
                                        ptKeys.Add(pt.CapturedReplies[ex].DedupKey ?? "");
                                    }

                                    for (int r = 0; r < res.Replies.Count; r++)
                                    {
                                        Step3CapturedReply rep = res.Replies[r];
                                        if (ptKeys.Contains(rep.DedupKey ?? "")) continue;
                                        ptKeys.Add(rep.DedupKey ?? "");
                                        pt.CapturedReplies.Add(rep);
                                        addedNow++;
                                        totalAdded++;
                                        AppendStep3ReplyCsv(g, pt, rep);
                                    }
                                    if (res.Replies.Count > 0) pt.RowStatus = "Replied";
                                }
                            }
                        }

                        AddRxLog(string.Format(CultureInfo.InvariantCulture,
                            "Evaluation {0}/{1} ({2}): {3} in range, {4} new added.",
                            i + 1, targets.Count, res.MatchedTitle ?? g.CsmDisplay, res.Replies.Count, addedNow));
                    }

                    string doneMsg = token.IsCancellationRequested
                        ? string.Format(CultureInfo.InvariantCulture, "Stopped. Search OK: {0}/{1} | New replies: {2}", searchOk, targets.Count, totalAdded)
                        : string.Format(CultureInfo.InvariantCulture, "Done! Search OK: {0}/{1} | New replies: {2}", searchOk, targets.Count, totalAdded);
                    lock (stateLock) { step3RxStatusMsg = doneMsg; }
                    AddRxLog(doneMsg);
                }
                catch (OperationCanceledException)
                {
                    lock (stateLock) { step3RxStatusMsg = "Capture stopped."; }
                    AddRxLog("Capture stopped.");
                }
                catch (Exception ex)
                {
                    lock (stateLock) { step3RxStatusMsg = "Capture error: " + ex.Message; }
                    AddRxLog("Capture error: " + ex.Message);
                }
                finally
                {
                    lock (stateLock) { step3RxBusy = false; }
                }
            });
        }

        private void SeedBaseUpdateIfEmpty()
        {
            if (installedUpdates.Count > 0) return;
            Dictionary<string, object> baseUpd = new Dictionary<string, object>();
            baseUpd["version"] = "10.35.0";
            baseUpd["releaseDate"] = "2026-12-27";
            baseUpd["installedAt"] = "Built-in";
            baseUpd["releaseNotes"] = new List<string>
            {
                "Core Inter-Transfer Monitor + Step 3 WhatsApp Bulk Sender & Timeline Receiver",
                "Movable, resizable columns + Planning Physical Qty sync",
                "GitHub Auto-Update (manifest patches + EXE self-update from " + GitHubRepo + ")"
            };
            baseUpd["newColumns"] = new List<object>();
            baseUpd["patchScript"] = "";
            baseUpd["isBase"] = true;
            installedUpdates.Add(baseUpd);
            activeVersion = "10.35.0";
        }

        private void LoadUpdateState()
        {
            lock (stateLock)
            {
                installedUpdates.Clear();
                savedColumnLayout = new List<Dictionary<string, object>>();
                savedPhysicalQtyByKey.Clear();
                try
                {
                    if (File.Exists(updateStatePath))
                    {
                        string raw = File.ReadAllText(updateStatePath, Encoding.UTF8);
                        JavaScriptSerializer js = new JavaScriptSerializer();
                        js.MaxJsonLength = int.MaxValue;
                        Dictionary<string, object> root = js.DeserializeObject(raw) as Dictionary<string, object>;
                        if (root != null)
                        {
                            string av = BodyString(root, "activeVersion");
                            if (!string.IsNullOrEmpty(av)) activeVersion = av;
                            string lsha = BodyString(root, "lastGithubCommitSha");
                            if (!string.IsNullOrEmpty(lsha)) lastGithubCommitSha = lsha;
                            if (root.ContainsKey("installedUpdates") && root["installedUpdates"] is ArrayList)
                            {
                                ArrayList arr = (ArrayList)root["installedUpdates"];
                                for (int i = 0; i < arr.Count; i++)
                                {
                                    Dictionary<string, object> item = arr[i] as Dictionary<string, object>;
                                    if (item != null) installedUpdates.Add(item);
                                }
                            }
                            if (root.ContainsKey("columnLayout") && root["columnLayout"] is ArrayList)
                            {
                                ArrayList arr = (ArrayList)root["columnLayout"];
                                for (int i = 0; i < arr.Count; i++)
                                {
                                    Dictionary<string, object> col = arr[i] as Dictionary<string, object>;
                                    if (col != null) savedColumnLayout.Add(col);
                                }
                            }
                            if (root.ContainsKey("physicalQtyByKey") && root["physicalQtyByKey"] is Dictionary<string, object>)
                            {
                                Dictionary<string, object> pq = (Dictionary<string, object>)root["physicalQtyByKey"];
                                foreach (KeyValuePair<string, object> kv in pq)
                                {
                                    savedPhysicalQtyByKey[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? "pending";
                                }
                            }
                        }
                    }
                }
                catch { }
                SeedBaseUpdateIfEmpty();
            }
        }

        private void SaveUpdateState()
        {
            try
            {
                Dictionary<string, object> root = new Dictionary<string, object>();
                root["activeVersion"] = activeVersion;
                root["lastGithubCommitSha"] = lastGithubCommitSha;
                root["installedUpdates"] = installedUpdates;
                root["columnLayout"] = savedColumnLayout;
                root["physicalQtyByKey"] = savedPhysicalQtyByKey;
                JavaScriptSerializer js = new JavaScriptSerializer();
                js.MaxJsonLength = int.MaxValue;
                File.WriteAllText(updateStatePath, js.Serialize(root), Encoding.UTF8);
            }
            catch { }
        }

        internal Dictionary<string, object> BuildUpdateStateObj()
        {
            SeedBaseUpdateIfEmpty();
            Dictionary<string, object> o = new Dictionary<string, object>();
            o["activeVersion"] = activeVersion;
            o["githubRepo"] = GitHubRepo;
            o["githubBranch"] = GitHubBranch;
            o["lastGithubCommitSha"] = lastGithubCommitSha;
            o["installedUpdates"] = new List<Dictionary<string, object>>(installedUpdates);
            o["columnLayout"] = new List<Dictionary<string, object>>(savedColumnLayout);
            List<object> mergedCols = new List<object>();
            for (int i = installedUpdates.Count - 1; i >= 0; i--)
            {
                Dictionary<string, object> u = installedUpdates[i];
                if (u.ContainsKey("newColumns") && u["newColumns"] is System.Collections.IEnumerable)
                {
                    foreach (object c in (System.Collections.IEnumerable)u["newColumns"]) mergedCols.Add(c);
                }
            }
            o["newColumns"] = mergedCols;
            return o;
        }

        public void InstallUpdateManifest(Dictionary<string, object> manifest)
        {
            string ver = BodyString(manifest, "version").Trim();
            if (string.IsNullOrEmpty(ver)) throw new Exception("Manifest missing 'version'.");

            Dictionary<string, object> entry = new Dictionary<string, object>();
            entry["version"] = ver;
            entry["releaseDate"] = BodyString(manifest, "releaseDate");
            entry["installedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            entry["releaseNotes"] = manifest.ContainsKey("releaseNotes") ? manifest["releaseNotes"] : new List<object>();
            entry["newColumns"] = manifest.ContainsKey("newColumns") ? manifest["newColumns"] : new List<object>();
            entry["patchScript"] = BodyString(manifest, "patchScript");
            entry["isBase"] = false;

            lock (stateLock)
            {
                SeedBaseUpdateIfEmpty();
                for (int i = installedUpdates.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(BodyString(installedUpdates[i], "version"), ver, StringComparison.OrdinalIgnoreCase) &&
                        !Convert.ToBoolean(installedUpdates[i].ContainsKey("isBase") ? installedUpdates[i]["isBase"] : false, CultureInfo.InvariantCulture))
                    {
                        installedUpdates.RemoveAt(i);
                    }
                }
                installedUpdates.Insert(0, entry);
                activeVersion = ver;
                string gsha = BodyString(manifest, "githubCommitSha");
                if (!string.IsNullOrEmpty(gsha)) lastGithubCommitSha = gsha;
                SaveUpdateState();
            }
        }

        public void DeleteInstalledUpdate(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) throw new Exception("Version is required.");
            lock (stateLock)
            {
                bool removed = false;
                for (int i = installedUpdates.Count - 1; i >= 0; i--)
                {
                    Dictionary<string, object> item = installedUpdates[i];
                    if (string.Equals(BodyString(item, "version"), version.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        bool isBase = item.ContainsKey("isBase") && Convert.ToBoolean(item["isBase"], CultureInfo.InvariantCulture);
                        if (isBase) throw new Exception("Base version cannot be deleted.");
                        installedUpdates.RemoveAt(i);
                        removed = true;
                    }
                }
                if (!removed) throw new Exception("Update version not found: " + version);
                SeedBaseUpdateIfEmpty();
                activeVersion = BodyString(installedUpdates[0], "version");
                SaveUpdateState();
            }
        }

        internal Dictionary<string, object> CheckGitHubUpdate()
        {
            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["repo"] = GitHubRepo;
            resp["branch"] = GitHubBranch;

            string currentExePath = Process.GetCurrentProcess().MainModule.FileName;
            string currentExeName = Path.GetFileName(currentExePath);
            if (string.IsNullOrEmpty(currentExeName) || currentExeName.IndexOf("InterTransferTool", StringComparison.OrdinalIgnoreCase) < 0)
            {
                currentExeName = "InterTransferTool_v18.exe";
            }

            string commitSha = "";
            string commitMsg = "";
            string commitDate = "";

            using (WebClient wc = new WebClient())
            {
                wc.Encoding = Encoding.UTF8;
                wc.Headers.Add("User-Agent", "InterTransferMonitor");
                wc.Headers.Add("Accept", "application/vnd.github+json");
                string apiUrl = string.Format(CultureInfo.InvariantCulture, "https://api.github.com/repos/{0}/commits/{1}", GitHubRepo, GitHubBranch);
                string commitJson = wc.DownloadString(apiUrl);
                JavaScriptSerializer js = new JavaScriptSerializer();
                js.MaxJsonLength = int.MaxValue;
                Dictionary<string, object> cObj = js.DeserializeObject(commitJson) as Dictionary<string, object>;
                if (cObj != null)
                {
                    commitSha = BodyString(cObj, "sha");
                    Dictionary<string, object> inner = cObj.ContainsKey("commit") ? (cObj["commit"] as Dictionary<string, object>) : null;
                    if (inner != null)
                    {
                        commitMsg = BodyString(inner, "message");
                        Dictionary<string, object> author = inner.ContainsKey("author") ? (inner["author"] as Dictionary<string, object>) : null;
                        if (author != null) commitDate = BodyString(author, "date");
                    }
                }
            }

            Dictionary<string, object> manifestObj = null;
            try
            {
                using (WebClient wc2 = new WebClient())
                {
                    wc2.Encoding = Encoding.UTF8;
                    wc2.Headers.Add("User-Agent", "InterTransferMonitor");
                    string rawUrl = string.Format(CultureInfo.InvariantCulture, "https://raw.githubusercontent.com/{0}/{1}/update_manifest.json?t={2}", GitHubRepo, GitHubBranch, DateTime.UtcNow.Ticks);
                    string rawManifest = wc2.DownloadString(rawUrl);
                    JavaScriptSerializer js2 = new JavaScriptSerializer();
                    js2.MaxJsonLength = int.MaxValue;
                    manifestObj = js2.DeserializeObject(rawManifest) as Dictionary<string, object>;
                }
            }
            catch { }

            string exeUrl = string.Format(CultureInfo.InvariantCulture, "https://raw.githubusercontent.com/{0}/{1}/{2}", GitHubRepo, GitHubBranch, currentExeName);
            if (manifestObj != null)
            {
                string mExe = BodyString(manifestObj, "exeUrl");
                if (!string.IsNullOrEmpty(mExe)) exeUrl = mExe;
                if (!string.IsNullOrEmpty(commitSha)) manifestObj["githubCommitSha"] = commitSha;
            }

            string lastSha;
            lock (stateLock) { lastSha = lastGithubCommitSha; }

            resp["commitSha"] = commitSha;
            resp["shortSha"] = commitSha.Length >= 7 ? commitSha.Substring(0, 7) : commitSha;
            resp["commitMessage"] = commitMsg;
            resp["commitDate"] = commitDate;
            resp["lastInstalledSha"] = lastSha;
            resp["hasManifest"] = (manifestObj != null);
            resp["manifest"] = manifestObj;
            resp["exeUrl"] = exeUrl;
            resp["exeName"] = currentExeName;
            resp["hasExeUpdate"] = !string.IsNullOrEmpty(commitSha) && !string.Equals(commitSha, lastSha, StringComparison.OrdinalIgnoreCase);
            return resp;
        }

        internal Dictionary<string, object> InstallGitHubExeAndRestart(string exeUrl, string commitSha, string version)
        {
            if (string.IsNullOrWhiteSpace(exeUrl)) throw new Exception("EXE download URL is required.");
            if (!exeUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) &&
                !exeUrl.StartsWith("https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase) &&
                !exeUrl.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception("Untrusted update URL.");
            }

            string currentExePath = Process.GetCurrentProcess().MainModule.FileName;
            string tempNewPath = currentExePath + ".new";
            string backupPath = currentExePath + ".bak";

            using (WebClient wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "InterTransferMonitor");
                wc.DownloadFile(exeUrl, tempNewPath);
            }

            FileInfo fi = new FileInfo(tempNewPath);
            if (!fi.Exists || fi.Length < 50000)
            {
                try { if (File.Exists(tempNewPath)) File.Delete(tempNewPath); } catch { }
                throw new Exception("Downloaded file is invalid or too small.");
            }

            byte[] hdr = new byte[2];
            using (FileStream fs = File.OpenRead(tempNewPath))
            {
                fs.Read(hdr, 0, 2);
            }
            if (hdr[0] != (byte)'M' || hdr[1] != (byte)'Z')
            {
                try { File.Delete(tempNewPath); } catch { }
                throw new Exception("Downloaded file is not a valid Windows executable.");
            }

            lock (stateLock)
            {
                if (!string.IsNullOrEmpty(commitSha)) lastGithubCommitSha = commitSha;
                if (!string.IsNullOrWhiteSpace(version))
                {
                    Dictionary<string, object> entry = new Dictionary<string, object>();
                    entry["version"] = version.Trim();
                    entry["releaseDate"] = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    entry["installedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    entry["releaseNotes"] = new List<string> { "Updated executable from GitHub (" + (commitSha.Length >= 7 ? commitSha.Substring(0, 7) : commitSha) + ")" };
                    entry["newColumns"] = new List<object>();
                    entry["patchScript"] = "";
                    entry["isBase"] = false;
                    installedUpdates.Insert(0, entry);
                    activeVersion = version.Trim();
                }
                SaveUpdateState();
            }

            string cmdPath = Path.Combine(Path.GetTempPath(), "itm_self_update_" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) + ".cmd");
            string script = string.Format(
                CultureInfo.InvariantCulture,
                "@echo off\r\n" +
                "timeout /t 2 /nobreak >nul\r\n" +
                "if exist \"{1}\" del /f /q \"{1}\"\r\n" +
                "if exist \"{0}\" move /y \"{0}\" \"{1}\"\r\n" +
                "move /y \"{2}\" \"{0}\"\r\n" +
                "start \"\" \"{0}\"\r\n" +
                "del /f /q \"%~f0\"\r\n",
                currentExePath,
                backupPath,
                tempNewPath);
            File.WriteAllText(cmdPath, script, Encoding.ASCII);

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = "cmd.exe";
            psi.Arguments = "/c \"" + cmdPath + "\"";
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            Process.Start(psi);

            shutdownRequested = true;
            Dictionary<string, object> resp = new Dictionary<string, object>();
            resp["ok"] = true;
            resp["restarting"] = true;
            return resp;
        }

        private string BuildPlanningPhysicalQtySummary(string spareCode)
        {
            if (string.IsNullOrWhiteSpace(spareCode)) return "";
            List<string> parts = new List<string>();
            foreach (CsmPhysicalCheckGroup g in step3GroupsByCsm.Values)
            {
                if (g.Parts == null) continue;
                for (int p = 0; p < g.Parts.Count; p++)
                {
                    Step3PartItem pt = g.Parts[p];
                    if (string.Equals(pt.SpareCode, spareCode, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(pt.PhysicalAvailQty) &&
                        !string.Equals(pt.PhysicalAvailQty, "pending", StringComparison.OrdinalIgnoreCase))
                    {
                        parts.Add((g.CsmDisplay ?? "") + ": " + pt.PhysicalAvailQty);
                    }
                }
            }
            return string.Join("; ", parts.ToArray());
        }

        private static bool ContainsCI(string hay, string needle)
        {
            return !string.IsNullOrEmpty(hay) && hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string BodyString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return "";
            return Convert.ToString(dict[key], CultureInfo.InvariantCulture) ?? "";
        }

        private static int ParseQueryInt(string raw, int fallback)
        {
            int v;
            return int.TryParse(raw, out v) ? v : fallback;
        }

        private static int ParseObjInt(Dictionary<string, object> dict, string key, int fallback)
        {
            if (dict == null) return fallback;
            object val;
            if (!dict.TryGetValue(key, out val) || val == null) return fallback;
            int parsed;
            return int.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), out parsed) ? parsed : fallback;
        }

        private static string GetStr(Dictionary<string, object> dict, string key)
        {
            if (dict == null) return "";
            object val;
            if (dict.TryGetValue(key, out val) && val != null)
            {
                return Convert.ToString(val, CultureInfo.InvariantCulture);
            }
            return "";
        }

        private static Dictionary<string, object> ReadJsonBody(HttpListenerRequest req)
        {
            using (StreamReader reader = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                string raw = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(raw)) return new Dictionary<string, object>();
                JavaScriptSerializer js = new JavaScriptSerializer();
                js.MaxJsonLength = int.MaxValue;
                return js.DeserializeObject(raw) as Dictionary<string, object> ?? new Dictionary<string, object>();
            }
        }

        private static void WriteJson(HttpListenerResponse resp, int statusCode, object obj)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            WriteText(resp, statusCode, "application/json; charset=utf-8", js.Serialize(obj));
        }

        private static void WriteText(HttpListenerResponse resp, int statusCode, string contentType, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
            resp.StatusCode = statusCode;
            resp.ContentType = contentType;
            resp.ContentLength64 = bytes.Length;
            resp.OutputStream.Write(bytes, 0, bytes.Length);
            resp.OutputStream.Close();
        }

        private static string BuildHtmlPage()
        {
            return @"<!DOCTYPE html>
<html lang=""en"" class=""h-full bg-slate-50"">
<head>
  <meta charset=""UTF-8"">
  <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
  <title>Inter-Transfer Monitor — Service Operation Monitoring Tool (v10.34)</title>
  <script src=""https://cdn.tailwindcss.com""></script>
  <link rel=""preconnect"" href=""https://fonts.googleapis.com"">
  <link rel=""preconnect"" href=""https://fonts.gstatic.com"" crossorigin>
  <link href=""https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700;800&display=swap"" rel=""stylesheet"">
  <style>
    body { font-family: 'Inter', -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; }
    ::-webkit-scrollbar { width: 8px; height: 8px; }
    ::-webkit-scrollbar-track { background: #f1f5f9; }
    ::-webkit-scrollbar-thumb { background: #cbd5e1; border-radius: 999px; }
    ::-webkit-scrollbar-thumb:hover { background: #94a3b8; }
    .s3-table-wrap { overflow: auto; flex: 1 1 0%; min-height: 0; overscroll-behavior: contain; }
    #step3View thead tr.header-titles th { position: sticky; top: 0; z-index: 20; background-color: #f1f5f9; height: 30px; white-space: nowrap; }
    #step3View thead tr.header-filters th { position: sticky; top: 30px; z-index: 20; background-color: #f8fafc; box-shadow: inset 0 -1px 0 #cbd5e1; height: 34px; }
    .sticky-csm-cell { position: sticky; top: 64px; background-color: #ffffff; z-index: 5; }
    .line-clamp-2 { display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; overflow: hidden; }
    .col-resizer { position: absolute; right: 0; top: 0; bottom: 0; width: 6px; cursor: col-resize; z-index: 25; }
    .col-resizer:hover { background: rgba(99, 102, 241, 0.35); }
    #step3View table { table-layout: fixed; }
  </style>
</head>
<body class=""h-full flex overflow-hidden text-slate-800 bg-slate-50"">

  <!-- Dark Slate-900 Sidebar -->
  <aside class=""w-60 shrink-0 bg-slate-900 text-slate-300 flex flex-col justify-between border-r border-slate-800"">
    <div>
      <div class=""h-16 flex items-center px-5 border-b border-slate-800 gap-3"">
        <div class=""w-8 h-8 rounded-lg bg-indigo-600 flex items-center justify-center text-white font-bold shadow-md shadow-indigo-500/20"">
          <svg class=""w-5 h-5"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M8 7h12m0 0l-4-4m4 4l-4 4m0 6H4m0 0l4 4m-4-4l4-4""/></svg>
        </div>
        <div>
          <h1 class=""text-sm font-bold text-white tracking-wide"">INTER-TRANSFER</h1>
          <p class=""text-[10px] text-slate-400 font-medium uppercase tracking-wider"">Monitor v10.34</p>
        </div>
      </div>

      <nav class=""p-3 space-y-1.5 text-sm"">
        <div>
          <button type=""button"" onclick=""toggleNavGroup('planning')"" class=""w-full flex items-center justify-between px-3 py-2 rounded-lg text-slate-200 hover:bg-slate-800 font-semibold transition"">
            <span class=""flex items-center gap-2.5"">
              <svg class=""w-4 h-4 text-indigo-400"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M9 5H7a2 2 0 00-2 2v12a2 2 0 002 2h10a2 2 0 002-2V7a2 2 0 00-2-2h-2M9 5a2 2 0 002 2h2a2 2 0 002-2M9 5a2 2 0 012-2h2a2 2 0 012 2""/></svg>
              Planning
            </span>
            <svg id=""chev-planning"" class=""w-3.5 h-3.5 text-slate-400 transition-transform"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M19 9l-7 7-7-7""/></svg>
          </button>
          <div id=""navGroup-planning"" class=""mt-1 pl-3 space-y-1"">
            <button type=""button"" onclick=""setNav('step1'); document.getElementById('csmUser').focus();"" id=""nav-step1"" class=""nav-btn w-full flex items-center gap-2.5 px-3 py-2 rounded-lg bg-indigo-600/15 text-indigo-400 font-semibold text-xs transition"">
              <span class=""w-4 h-4 rounded-full bg-indigo-500/20 text-indigo-300 flex items-center justify-center text-[10px] font-bold"">1</span>
              Step 1 · CSM Sync
            </button>
            <button type=""button"" onclick=""setNav('step2'); document.getElementById('websUser').focus();"" id=""nav-step2"" class=""nav-btn w-full flex items-center gap-2.5 px-3 py-2 rounded-lg text-slate-400 hover:bg-slate-800 hover:text-white font-medium text-xs transition"">
              <span class=""w-4 h-4 rounded-full bg-emerald-500/20 text-emerald-300 flex items-center justify-center text-[10px] font-bold"">2</span>
              Step 2 · WEBS Stock
            </button>
          </div>
        </div>

        <div>
          <button type=""button"" onclick=""toggleNavGroup('comm')"" class=""w-full flex items-center justify-between px-3 py-2 rounded-lg text-slate-200 hover:bg-slate-800 font-semibold transition"">
            <span class=""flex items-center gap-2.5"">
              <svg class=""w-4 h-4 text-emerald-400"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M8 12h.01M12 12h.01M16 12h.01M21 12c0 4.418-4.03 8-9 8a9.863 9.863 0 01-4.255-.949L3 20l1.395-3.72C3.512 15.042 3 13.574 3 12c0-4.418 4.03-8 9-8s9 3.582 9 8z""/></svg>
              Communication
            </span>
            <svg id=""chev-comm"" class=""w-3.5 h-3.5 text-slate-400 transition-transform"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M19 9l-7 7-7-7""/></svg>
          </button>
          <div id=""navGroup-comm"" class=""mt-1 pl-3 space-y-1"">
            <button type=""button"" onclick=""setNav('step3'); loadStep3();"" id=""nav-step3"" class=""nav-btn w-full flex items-center justify-between px-3 py-2 rounded-lg text-slate-400 hover:bg-slate-800 hover:text-white font-medium text-xs transition"">
              <span class=""flex items-center gap-2.5 text-left"">
                <span class=""w-4 h-4 shrink-0 rounded-full bg-emerald-500/20 text-emerald-300 flex items-center justify-center text-[10px] font-bold"">3</span>
                <span>Step 3 · Physical Stock Check</span>
              </span>
              <span id=""navStep3Badge"" class=""px-2 py-0.5 text-[10px] rounded-full bg-emerald-500/20 text-emerald-300 font-bold"">0</span>
            </button>
          </div>
        </div>

        <button type=""button"" onclick=""exportCsv()"" class=""w-full flex items-center gap-3 px-3 py-2.5 rounded-lg text-slate-400 hover:bg-slate-800 hover:text-white font-medium transition"">
          <svg class=""w-4 h-4"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M4 16v1a3 3 0 003 3h10a3 3 0 003-3v-1m-4-4l-4 4m0 0l-4-4m4 4V4""/></svg>
          Export Center
        </button>

        <div>
          <button type=""button"" id=""nav-update"" onclick=""toggleNavGroup('update')"" class=""w-full flex items-center justify-between px-3 py-2 rounded-lg text-slate-200 hover:bg-slate-800 font-semibold transition"">
            <span class=""flex items-center gap-2.5"">
              <span class=""text-indigo-400 text-sm"">&#8635;</span>
              Software Update
              <span id=""navUpdateBadge"" class=""hidden px-1.5 py-0.5 rounded-full bg-emerald-500 text-white text-[10px] font-bold leading-none"">1</span>
            </span>
            <svg id=""chev-update"" class=""w-3.5 h-3.5 text-slate-400 transition-transform"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M19 9l-7 7-7-7""/></svg>
          </button>
          <div id=""navGroup-update"" class=""hidden mt-1 pl-3 space-y-1"">
            <button type=""button"" id=""nav-check-updates"" onclick=""openUpdateCheckModal()"" class=""w-full flex items-center justify-between gap-2 px-3 py-2 rounded-lg text-slate-300 hover:bg-slate-800 hover:text-white font-medium text-xs transition text-left"">
              <span>&#8635; Check for Updates</span>
              <span id=""navCheckUpdateBadge"" class=""hidden px-1.5 py-0.5 rounded-full bg-emerald-500 text-white text-[10px] font-bold leading-none"">NEW</span>
            </button>
            <button type=""button"" id=""nav-update-history"" onclick=""openUpdateHistoryModal()"" class=""w-full flex items-center gap-2 px-3 py-2 rounded-lg text-slate-300 hover:bg-slate-800 hover:text-white font-medium text-xs transition text-left"">
              <span>&#128220; Update History</span>
            </button>
          </div>
        </div>
      </nav>
    </div>

    <div class=""p-4 border-t border-slate-800 space-y-2 text-xs"">
      <div class=""flex items-center justify-between text-slate-400"">
        <span>Tool Status</span>
        <span class=""text-emerald-400 font-semibold"">● Online</span>
      </div>
      <div id=""sidebarWebs"" class=""text-[11px] text-slate-500 truncate"">WEBS: Not signed in</div>
      <button type=""button"" onclick=""shutdownApp()"" class=""w-full mt-2 px-3 py-2 rounded-lg bg-slate-800 hover:bg-rose-600/20 hover:text-rose-300 text-slate-400 font-medium transition text-left"">
        Exit Application
      </button>
    </div>
  </aside>

  <!-- Main Content -->
  <main class=""flex-1 min-w-0 flex flex-col overflow-hidden"">
    <!-- Top Navbar -->
    <header class=""h-16 bg-white border-b border-slate-200 flex items-center justify-between px-6 shrink-0 gap-4"">
      <div class=""flex items-center gap-5 flex-1 max-w-2xl"">
        <div class=""hidden xl:block shrink-0"">
          <h2 class=""text-[11px] font-semibold text-slate-400 uppercase tracking-wider"">Service Operation Tool</h2>
          <p class=""text-sm font-bold text-slate-800"">Inter-Transfer Monitor</p>
        </div>
        <div class=""relative w-full"">
          <svg class=""absolute left-3 top-2.5 w-4 h-4 text-slate-400"" fill=""none"" stroke=""currentColor"" viewBox=""0 0 24 24""><path stroke-linecap=""round"" stroke-linejoin=""round"" stroke-width=""2"" d=""M21 21l-6-6m2-5a7 7 0 11-14 0 7 7 0 0114 0z""/></svg>
          <input id=""searchInput"" type=""text"" oninput=""renderTable(); renderStep3();"" placeholder=""Search service center, SR, spare code, parts, available CSM...""
                 class=""w-full bg-slate-100 hover:bg-slate-50 border border-transparent focus:border-indigo-500 focus:bg-white rounded-lg pl-10 pr-4 py-2 text-sm text-slate-800 placeholder-slate-400 focus:outline-none transition"">
        </div>
      </div>

      <div class=""flex items-center gap-3 shrink-0"">
        <span id=""toastPill"" class=""hidden px-3 py-1 rounded-full bg-emerald-50 text-emerald-700 border border-emerald-200 text-xs font-semibold""></span>
        <button type=""button"" onclick=""openUpdateCheckModal()"" id=""hdrUpdateBell"" class=""hidden px-3 py-1.5 rounded-full bg-emerald-600 hover:bg-emerald-700 text-white text-xs font-bold shadow-sm transition cursor-pointer"">&#128276; Update Available</button>
        <button type=""button"" onclick=""saveAppState()"" title=""Save (Ctrl+S)"" class=""px-3 py-1.5 rounded-lg border border-slate-200 bg-white hover:bg-slate-50 text-slate-700 text-xs font-semibold transition cursor-pointer"">Save (Ctrl+S)</button>
        <div id=""syncPill"" class=""flex items-center gap-1.5 px-3 py-1.5 rounded-full border bg-amber-50 text-amber-700 border-amber-200 text-xs font-medium"">
          <span id=""syncDot"" class=""w-2 h-2 rounded-full bg-amber-500""></span>
          <span id=""syncText"">Not synced</span>
        </div>
        <div id=""userPill"" class=""px-3 py-1.5 rounded-full bg-slate-100 text-slate-700 text-xs font-semibold"">Not signed in</div>
      </div>
    </header>

    <!-- GitHub Update Notification Banner -->
    <div id=""ghUpdateBanner"" class=""hidden bg-emerald-600 text-white px-6 py-2 flex items-center justify-between gap-4 text-xs shrink-0"">
      <div class=""flex items-center gap-2 min-w-0"">
        <span class=""font-bold shrink-0"">&#128276; GitHub Update Available <span id=""ghBannerVer"" class=""font-mono bg-emerald-700/80 px-1.5 py-0.5 rounded""></span>:</span>
        <span id=""ghBannerMsg"" class=""truncate""></span>
      </div>
      <div class=""flex items-center gap-2 shrink-0"">
        <button type=""button"" onclick=""openUpdateCheckModal()"" class=""px-3 py-1 rounded-lg bg-white text-emerald-700 font-bold hover:bg-emerald-50 cursor-pointer"">View &amp; Update</button>
        <button type=""button"" onclick=""document.getElementById('ghUpdateBanner').classList.add('hidden')"" class=""px-2 py-1 rounded-lg bg-emerald-700/60 hover:bg-emerald-700 text-white font-semibold cursor-pointer"">&#10005;</button>
      </div>
    </div>

    <!-- Scrollable Body -->
    <div id=""partsViewWrap"" class=""flex-1 min-h-0 flex flex-col p-5 gap-4 overflow-hidden"">
      <!-- 3-Card Row -->
      <div class=""grid grid-cols-1 lg:grid-cols-3 gap-4 shrink-0"">
        <!-- Hero KPI Card -->
        <div class=""bg-gradient-to-br from-indigo-600 via-indigo-700 to-violet-800 rounded-xl p-5 text-white shadow-lg shadow-indigo-500/10 flex flex-col justify-between relative overflow-hidden"">
          <div class=""absolute -right-10 -top-10 w-36 h-36 bg-white/5 rounded-full blur-2xl""></div>
          <div>
            <div class=""flex justify-between items-start"">
              <span class=""text-[11px] font-semibold uppercase tracking-wider text-indigo-200"">System Dashboard</span>
              <span class=""text-[10px] bg-white/20 px-2 py-0.5 rounded-full font-mono"">v10.34</span>
            </div>
            <h3 class=""text-lg font-extrabold mt-1.5 tracking-tight"">INTER-TRANSFER MONITOR</h3>
            <p id=""heroSub"" class=""text-xs text-indigo-100 mt-1 opacity-95"">COMPUTER · 0 Pending · 0 Can be Inter-transfer</p>
          </div>
          <div class=""mt-4 flex items-center justify-between border-t border-white/15 pt-3 text-xs"">
            <span class=""inline-flex items-center gap-1.5 text-indigo-100 font-medium""><span class=""w-2 h-2 rounded-full bg-emerald-400""></span> Auto-Match ON</span>
            <span id=""heroTotalPp"" class=""bg-white/15 px-2.5 py-1 rounded-md font-mono font-semibold"">Total PP: 0</span>
          </div>
        </div>

        <!-- Step 1 Card -->
        <div class=""bg-white border border-slate-200 rounded-xl p-4 shadow-sm"">
          <div class=""flex items-center justify-between border-b border-slate-100 pb-2.5 mb-3"">
            <h4 class=""text-sm font-bold text-slate-800 flex items-center gap-2"">
              <span class=""w-5 h-5 rounded-full bg-indigo-100 text-indigo-700 flex items-center justify-center text-xs font-bold"">1</span>
              Step 1 · CSM Sync
            </h4>
            <span id=""s1Status"" class=""text-[11px] text-slate-400 font-medium"">Ready</span>
          </div>
          <div class=""grid grid-cols-2 gap-2.5 mb-2.5"">
            <div>
              <label class=""block text-[10px] font-semibold text-slate-500 uppercase tracking-wider mb-1"">Login ID</label>
              <input id=""csmUser"" type=""text"" placeholder=""Login ID"" class=""w-full text-xs border border-slate-200 rounded-lg px-2.5 py-1.5 focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 outline-none"">
            </div>
            <div>
              <div class=""flex justify-between items-center mb-1"">
                <label class=""block text-[10px] font-semibold text-slate-500 uppercase tracking-wider"">Password</label>
                <label class=""flex items-center gap-1 text-[10px] text-slate-500 cursor-pointer"">
                  <input type=""checkbox"" onchange=""document.getElementById('csmPass').type = this.checked ? 'text' : 'password'"" class=""w-3 h-3""> Show
                </label>
              </div>
              <input id=""csmPass"" type=""password"" placeholder=""••••"" onkeydown=""if(event.key==='Enter') fetchStep1()"" class=""w-full text-xs border border-slate-200 rounded-lg px-2.5 py-1.5 focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 outline-none"">
            </div>
          </div>
          <div class=""flex items-end gap-2"">
            <div class=""flex-1"">
              <label class=""block text-[10px] font-semibold text-slate-500 uppercase tracking-wider mb-1"">Product</label>
              <select id=""csmProduct"" class=""w-full text-xs border border-slate-200 rounded-lg px-2.5 py-1.5 focus:border-indigo-500 outline-none bg-white"">
                <option value=""computer"">COMPUTER</option>
                <option value=""ebike"">E-BIKE</option>
                <option value=""ips"">IPS</option>
                <option value=""cellphone"">CELLPHONE</option>
              </select>
            </div>
            <button id=""btnFetch"" type=""button"" onclick=""fetchStep1()"" class=""px-3.5 py-1.5 bg-indigo-600 hover:bg-indigo-700 text-white font-semibold text-xs rounded-lg shadow-sm transition cursor-pointer"">Fetch Table</button>
            <button type=""button"" onclick=""signOutStep1()"" class=""px-2.5 py-1.5 bg-slate-100 hover:bg-slate-200 text-slate-600 font-semibold text-xs rounded-lg border border-slate-200 transition cursor-pointer"">Out</button>
          </div>
        </div>

        <!-- Step 2 Card -->
        <div class=""bg-white border border-slate-200 rounded-xl p-4 shadow-sm"">
          <div class=""flex items-center justify-between border-b border-slate-100 pb-2.5 mb-3"">
            <h4 class=""text-sm font-bold text-slate-800 flex items-center gap-2"">
              <span class=""w-5 h-5 rounded-full bg-emerald-100 text-emerald-700 flex items-center justify-center text-xs font-bold"">2</span>
              Step 2 · WEBS Stock
            </h4>
            <span id=""s2Status"" class=""text-[11px] text-slate-400 font-medium truncate max-w-[160px]"">Idle</span>
          </div>
          <div class=""grid grid-cols-2 gap-2.5 mb-2.5"">
            <div>
              <label class=""block text-[10px] font-semibold text-slate-500 uppercase tracking-wider mb-1"">WEBS ID</label>
              <input id=""websUser"" type=""text"" placeholder=""Employee ID"" class=""w-full text-xs border border-slate-200 rounded-lg px-2.5 py-1.5 focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 outline-none"">
            </div>
            <div>
              <div class=""flex justify-between items-center mb-1"">
                <label class=""block text-[10px] font-semibold text-slate-500 uppercase tracking-wider"">HRMS Pass</label>
                <label class=""flex items-center gap-1 text-[10px] text-slate-500 cursor-pointer"">
                  <input type=""checkbox"" onchange=""document.getElementById('websPass').type = this.checked ? 'text' : 'password'"" class=""w-3 h-3""> Show
                </label>
              </div>
              <input id=""websPass"" type=""password"" placeholder=""••••"" onkeydown=""if(event.key==='Enter') checkStep2()"" class=""w-full text-xs border border-slate-200 rounded-lg px-2.5 py-1.5 focus:border-indigo-500 focus:ring-2 focus:ring-indigo-500/20 outline-none"">
            </div>
          </div>
          <div class=""flex items-end gap-2"">
            <div class=""flex-1 min-w-0"">
              <label class=""block text-[10px] font-semibold text-slate-500 uppercase tracking-wider mb-1"">Date</label>
              <input id=""websDate"" type=""date"" class=""w-full text-xs border border-slate-200 rounded-lg px-2 py-1.5 focus:border-indigo-500 outline-none"">
            </div>
            <button id=""btnWebs"" type=""button"" onclick=""checkStep2()"" class=""px-3 py-1.5 bg-teal-600 hover:bg-teal-700 text-white font-semibold text-xs rounded-lg shadow-sm transition cursor-pointer shrink-0"">Check Stock</button>
            <button id=""btnCancelWebs"" type=""button"" onclick=""cancelStep2()"" class=""hidden px-2.5 py-1.5 bg-rose-50 hover:bg-rose-100 text-rose-600 font-semibold text-xs rounded-lg border border-rose-200 transition cursor-pointer shrink-0"">Cancel</button>
            <button type=""button"" onclick=""signOutStep2()"" class=""px-2.5 py-1.5 bg-slate-100 hover:bg-slate-200 text-slate-600 font-semibold text-xs rounded-lg border border-slate-200 transition cursor-pointer shrink-0"">Out</button>
          </div>
        </div>
      </div>

      <!-- Toolbar / Filters -->
      <div class=""bg-white border border-slate-200 rounded-xl px-4 py-2.5 flex flex-wrap items-center justify-between gap-3 shadow-sm shrink-0"">
        <div class=""flex flex-wrap items-center gap-2.5"">
          <button id=""btnFilterInter"" type=""button"" onclick=""toggleFilter('inter')"" class=""px-3 py-1.5 rounded-full border bg-indigo-600 text-white border-indigo-600 text-xs font-semibold transition flex items-center gap-1.5 cursor-pointer"">
            <span>Inter-transfer (<span id=""cntInter"">0</span>)</span>
          </button>
          <button id=""btnFilterCanBe"" type=""button"" onclick=""toggleFilter('canbe')"" class=""px-3 py-1.5 rounded-full border bg-cyan-600 text-white border-cyan-600 text-xs font-semibold transition flex items-center gap-1.5 cursor-pointer"">
            <span>Can be Inter-transfer (<span id=""cntCanBe"">0</span>)</span>
          </button>
          <div class=""h-4 w-px bg-slate-200 mx-0.5""></div>
          <label class=""flex items-center gap-1.5 text-xs font-medium text-slate-600"">
            Min Qty:
            <input id=""minQty"" type=""number"" min=""1"" max=""999"" value=""1"" oninput=""onPickerChange()"" class=""w-14 text-xs font-semibold border border-slate-200 rounded-lg px-2 py-1 focus:border-indigo-500 outline-none"">
          </label>
          <label class=""flex items-center gap-1.5 text-xs font-medium text-slate-600"">
            Max CSMs:
            <select id=""maxCsms"" onchange=""onPickerChange()"" class=""text-xs font-semibold border border-slate-200 rounded-lg px-2 py-1 focus:border-indigo-500 outline-none bg-white"">
              <option value=""0"">All</option>
              <option value=""1"">Top 1</option>
              <option value=""2"">Top 2</option>
              <option value=""3"">Top 3</option>
              <option value=""5"">Top 5</option>
              <option value=""10"">Top 10</option>
            </select>
          </label>
          <span id=""shownBadge"" class=""text-xs font-semibold bg-slate-100 text-slate-700 px-2.5 py-1 rounded-md"">Shown: 0</span>
        </div>

        <div class=""flex gap-2"">
          <button type=""button"" onclick=""exportCsv()"" class=""flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold text-white bg-indigo-600 hover:bg-indigo-700 rounded-lg shadow-sm transition cursor-pointer"">Export CSV</button>
          <button type=""button"" onclick=""copyTable()"" class=""flex items-center gap-1.5 px-3 py-1.5 text-xs font-semibold text-slate-700 bg-white hover:bg-slate-50 border border-slate-200 rounded-lg shadow-sm transition cursor-pointer"">Copy Table</button>
        </div>
      </div>

      <!-- Data Table Card (native 2-finger vertical + horizontal scroll) -->
      <div class=""flex-1 min-h-0 bg-white border border-slate-200 rounded-xl shadow-sm overflow-hidden flex flex-col"">
        <div id=""tableScroll"" class=""flex-1 overflow-auto"">
          <table class=""w-full text-left border-collapse text-xs whitespace-nowrap"">
            <thead class=""bg-slate-50 border-b border-slate-200 text-[11px] font-bold uppercase tracking-wider text-slate-500 sticky top-0 z-10"">
              <tr>
                <th onclick=""sortBy('sl')"" class=""py-3 px-3 text-right cursor-pointer hover:text-slate-800"">SL</th>
                <th onclick=""sortBy('matchType')"" class=""py-3 px-3 cursor-pointer hover:text-slate-800"">Match Type</th>
                <th onclick=""sortBy('center')"" class=""py-3 px-3 cursor-pointer hover:text-slate-800"">Service Center</th>
                <th onclick=""sortBy('serviceNo')"" class=""py-3 px-3 cursor-pointer hover:text-slate-800"">Service No</th>
                <th onclick=""sortBy('customer')"" class=""py-3 px-3 cursor-pointer hover:text-slate-800"">Customer Name</th>
                <th onclick=""sortBy('parts')"" class=""py-3 px-3 cursor-pointer hover:text-slate-800"">Parts Name</th>
                <th onclick=""sortBy('spareCode')"" class=""py-3 px-3 cursor-pointer hover:text-slate-800"">Spare Code</th>
                <th onclick=""sortBy('srDur')"" class=""py-3 px-3 text-center cursor-pointer hover:text-slate-800"">SR Dur</th>
                <th onclick=""sortBy('ppDur')"" class=""py-3 px-3 text-center cursor-pointer hover:text-slate-800"">PP Dur</th>
                <th onclick=""sortBy('cs')"" class=""py-3 px-3 text-right cursor-pointer hover:text-slate-800"">CS</th>
                <th onclick=""sortBy('rm')"" class=""py-3 px-3 text-right cursor-pointer hover:text-slate-800"">RM</th>
                <th onclick=""sortBy('ns')"" class=""py-3 px-3 text-right cursor-pointer hover:text-slate-800"">NS</th>
                <th onclick=""sortBy('sstock')"" class=""py-3 px-3 text-right cursor-pointer hover:text-slate-800"">S.Stock</th>
                <th onclick=""sortBy('instruction')"" class=""py-3 px-3 cursor-pointer hover:text-slate-800"">Instruction</th>
                <th onclick=""sortBy('availableCsms')"" class=""py-3 px-3 min-w-[300px] cursor-pointer hover:text-slate-800"">Available CSMs</th>
                <th onclick=""sortBy('physicalQty')"" class=""py-3 px-3 min-w-[140px] cursor-pointer hover:text-slate-800"">Physical Qty</th>
              </tr>
            </thead>
            <tbody id=""tableBody"" class=""divide-y divide-slate-100"">
              <tr><td colspan=""16"" class=""py-12 text-center text-slate-400 text-sm"">Sign in to Step 1 and click <b>Fetch Table</b> to load Inter-transfer &amp; Can be Inter-transfer rows.</td></tr>
            </tbody>
          </table>
        </div>
      </div>
    </div>

    <!-- Step 3: Physical Stock Check (Compact Control Strip + Sticky Double Header + Filters) -->
    <div id=""step3View"" class=""hidden flex-1 min-h-0 flex flex-col p-3 gap-2 overflow-hidden text-xs"">
      <!-- Compact Control Strip -->
      <section class=""rounded-lg bg-white border border-slate-200 shadow-sm shrink-0"">
        <div class=""flex flex-wrap items-center justify-between gap-2 px-3 py-2"">
          <div class=""flex flex-wrap items-center gap-3"">
            <span class=""rounded-full bg-indigo-600 px-2.5 py-1 text-[10px] font-bold tracking-wide text-white uppercase"">Step 3 · Physical Stock Check</span>
            <div class=""flex flex-wrap items-center gap-3 font-semibold"">
              <span class=""text-indigo-700""><b id=""s3TotalCsms"">0</b> CSMs</span>
              <span class=""text-emerald-600""><b id=""s3SentCount"">0</b> Sent</span>
              <span class=""text-amber-600""><b id=""s3SelectedParts"">0</b> Selected</span>
              <span class=""text-violet-600""><b id=""s3RepliedCount"">0</b> Replied</span>
              <span class=""text-rose-600""><b id=""s3AvailCount"">0</b> Available</span>
            </div>
          </div>

          <div class=""flex items-center gap-2 text-slate-600"">
            <span id=""s3ContactMeta"">No contacts loaded yet.</span>
            <button type=""button"" onclick=""document.getElementById('s3SetupDrawer').classList.toggle('hidden')"" class=""rounded bg-indigo-50 px-2 py-0.5 font-semibold text-indigo-700 hover:bg-indigo-100 cursor-pointer"">Settings ▾</button>
          </div>

          <div class=""flex flex-wrap items-center gap-2"">
            <span id=""s3BulkStatus"" class=""text-[11px] font-medium px-2 py-0.5 rounded-full bg-emerald-50 text-emerald-700 border border-emerald-200"">Ready</span>
            <label class=""flex items-center gap-1 cursor-pointer select-none font-medium text-slate-700"">
              <input id=""s3AutoEnter"" type=""checkbox"" checked class=""rounded border-slate-300 text-emerald-600"" />
              <span>Auto-Enter</span>
            </label>
            <button type=""button"" id=""s3StartBtn"" onclick=""startStep3Bulk()"" class=""rounded bg-emerald-600 px-2.5 py-1 font-semibold text-white hover:bg-emerald-700 cursor-pointer"">Start Sending</button>
            <button type=""button"" id=""s3StopBtn"" onclick=""stopStep3Bulk()"" class=""rounded bg-rose-100 px-2.5 py-1 font-semibold text-rose-700 hover:bg-rose-200 cursor-pointer"">Stop</button>
          </div>
        </div>

        <div id=""s3SetupDrawer"" class=""hidden border-t border-slate-200 bg-slate-50 px-3 py-2.5 flex flex-wrap items-center justify-between gap-4"">
          <div class=""flex flex-wrap items-center gap-2"">
            <span class=""font-bold text-slate-700"">1. Contacts:</span>
            <input id=""s3FileInput"" type=""file"" accept="".xlsx,.csv,.tsv"" class=""hidden"" onchange=""importStep3File(this)"" />
            <button type=""button"" onclick=""document.getElementById('s3FileInput').click()"" class=""px-2.5 py-1 rounded bg-slate-900 text-white text-[11px] font-semibold hover:bg-slate-800"">Browse</button>
            <button type=""button"" onclick=""clearStep3Contacts()"" class=""px-2 py-1 rounded border border-slate-200 bg-white text-slate-600 text-[11px] hover:bg-slate-100"">Clear</button>
            <label class=""text-[11px] text-slate-500 ml-1"">CSM:</label><select id=""s3CsmCol"" onchange=""remapStep3Cols()"" class=""px-1.5 py-0.5 text-[11px] border border-slate-200 rounded bg-white""></select>
            <label class=""text-[11px] text-slate-500"">Officer:</label><select id=""s3NameCol"" onchange=""remapStep3Cols()"" class=""px-1.5 py-0.5 text-[11px] border border-slate-200 rounded bg-white""></select>
            <label class=""text-[11px] text-slate-500"">Mobile:</label><select id=""s3PhoneCol"" onchange=""remapStep3Cols()"" class=""px-1.5 py-0.5 text-[11px] border border-slate-200 rounded bg-white""></select>
          </div>
          <div class=""flex items-center gap-3"">
            <span class=""font-bold text-slate-700"">2. Timing:</span>
            <label class=""text-[11px] text-slate-600"">Chat Wait (s): <input id=""s3LoadWait"" type=""number"" value=""5"" min=""1"" max=""30"" class=""w-12 rounded border border-slate-300 bg-white px-1.5 py-0.5 text-[11px]"" /></label>
            <label class=""text-[11px] text-slate-600"">Gap (s): <input id=""s3GapSec"" type=""number"" value=""6"" min=""2"" max=""120"" class=""w-12 rounded border border-slate-300 bg-white px-1.5 py-0.5 text-[11px]"" /></label>
          </div>
        </div>
      </section>

      <!-- Merged Table Toolbar + Sticky Double-Header Table -->
      <div class=""flex-1 min-h-0 flex flex-col rounded-lg bg-white border border-slate-200 shadow-sm overflow-hidden"">
        <div class=""shrink-0 border-b border-slate-200 px-3 py-2 bg-white"">
          <div class=""flex flex-wrap items-center justify-between gap-2"">
            <div class=""flex items-center gap-1.5"">
              <button type=""button"" onclick=""selectAllStep3(true)"" class=""rounded border border-slate-300 bg-white px-2 py-1 font-medium hover:bg-slate-50 cursor-pointer"">Select All</button>
              <button type=""button"" onclick=""selectAllStep3(false)"" class=""rounded border border-slate-300 bg-white px-2 py-1 font-medium hover:bg-slate-50 cursor-pointer"">Select None</button>
              <button type=""button"" onclick=""clearS3ColumnFilters()"" class=""rounded border border-rose-200 bg-rose-50 px-2 py-1 font-semibold text-rose-700 hover:bg-rose-100 cursor-pointer"">Reset Filters</button>
              <button type=""button"" onclick=""resetS3Columns()"" class=""rounded border border-slate-300 bg-white px-2 py-1 font-medium text-slate-700 hover:bg-slate-50 cursor-pointer"">Reset Columns</button>
            </div>

            <div class=""flex flex-wrap items-center gap-2"">
              <span class=""font-bold text-slate-700"">Reply Receiver:</span>
              <input id=""s3RxFrom"" type=""datetime-local"" onchange=""s3RxUserEditedFrom = true;"" class=""rounded border border-slate-300 px-1.5 py-0.5 text-[11px]"" />
              <span class=""text-slate-500"">to</span>
              <input id=""s3RxTo"" type=""datetime-local"" onchange=""s3RxUserEditedTo = true;"" class=""rounded border border-slate-300 px-1.5 py-0.5 text-[11px]"" />
              <label class=""flex items-center gap-1 cursor-pointer select-none"">
                <input id=""s3RxOnlyIncoming"" type=""checkbox"" checked class=""rounded border-slate-300 text-indigo-600"" />
                <span>Incoming</span>
              </label>
              <span id=""s3RxStatus"" class=""text-[11px] font-medium px-2 py-0.5 rounded-full bg-slate-100 text-slate-700 border border-slate-200"">Ready</span>
              <button type=""button"" onclick=""openS3WaWeb()"" class=""rounded border border-slate-300 bg-white px-2 py-0.5 font-medium hover:bg-slate-50 cursor-pointer"">Open WA</button>
              <button type=""button"" id=""s3RxStartBtn"" onclick=""startS3ReplyCapture()"" class=""rounded bg-indigo-600 px-2.5 py-0.5 font-semibold text-white hover:bg-indigo-700 cursor-pointer"">Capture Replies</button>
              <button type=""button"" onclick=""restartS3ReplyCapture()"" class=""rounded border border-indigo-200 bg-indigo-50 px-2 py-0.5 font-semibold text-indigo-700 hover:bg-indigo-100 cursor-pointer"">&#8635; Restart Capture</button>
              <button type=""button"" onclick=""stopS3ReplyCapture()"" class=""rounded bg-rose-50 text-rose-600 border border-rose-200 px-2 py-0.5 font-semibold hover:bg-rose-100 cursor-pointer"">Stop</button>
              <a href=""/api/step3/replies-csv"" class=""rounded bg-slate-800 px-2.5 py-0.5 font-semibold text-white hover:bg-slate-900"">Export CSV</a>
            </div>
          </div>
          <pre id=""s3RxLog"" class=""hidden mt-2 max-h-20 overflow-y-auto p-2 rounded-lg bg-slate-900 text-emerald-300 text-[11px] font-mono leading-relaxed""></pre>
        </div>

        <div id=""s3TableWrap"" class=""s3-table-wrap"">
          <table class=""w-full border-collapse text-left"">
            <colgroup id=""s3ColGroup""></colgroup>
            <thead id=""s3TableHead""></thead>
            <tbody id=""s3TableBody"" class=""divide-y divide-slate-200""></tbody>
          </table>
        </div>
      </div>
    </div>
  </main>

  <div id=""s3Drawer"" class=""hidden fixed inset-0 bg-slate-900/40 z-50 flex justify-end"" onclick=""if(event.target===this) closeS3Drawer()"">
    <div class=""w-full max-w-lg bg-white h-full shadow-2xl border-l border-slate-200 flex flex-col"">
      <div class=""px-6 py-4 border-b border-slate-200 flex items-center justify-between"">
        <div><h3 id=""s3DCsm"" class=""text-base font-bold text-slate-800""></h3><p id=""s3DMeta"" class=""text-xs text-slate-500""></p></div>
        <button type=""button"" onclick=""closeS3Drawer()"" class=""px-2.5 py-1 rounded-lg border border-slate-200 text-slate-500 hover:bg-slate-100"">✕</button>
      </div>
      <div class=""flex-1 overflow-y-auto p-6 space-y-4"">
        <div>
          <label class=""block text-xs font-bold text-slate-600 uppercase mb-1.5"">Bengali WhatsApp SMS (Editable)</label>
          <textarea id=""s3DMsg"" rows=""11"" class=""w-full p-3 text-xs leading-relaxed border border-slate-200 rounded-xl bg-slate-50""></textarea>
        </div>
        <div>
          <h4 class=""text-xs font-bold text-slate-600 uppercase mb-2"">Captured WhatsApp Replies</h4>
          <div id=""s3DReplies"" class=""space-y-2""></div>
        </div>
        <div>
          <h4 class=""text-xs font-bold text-slate-600 uppercase mb-2"">Parts Included at This CSM</h4>
          <div id=""s3DParts"" class=""space-y-2""></div>
        </div>
      </div>
      <div class=""px-6 py-4 border-t border-slate-200 bg-slate-50 flex justify-end gap-2"">
        <button type=""button"" onclick=""captureSingleS3Drawer()"" class=""px-4 py-2 rounded-xl border border-indigo-200 bg-indigo-50 text-indigo-700 text-xs font-semibold hover:bg-indigo-100"">Capture This CSM</button>
        <button type=""button"" onclick=""copyS3DrawerMsg()"" class=""px-4 py-2 rounded-xl border border-slate-300 bg-white text-slate-700 text-xs font-semibold hover:bg-slate-100"">Copy Bengali SMS</button>
        <button type=""button"" onclick=""saveAndSendS3Drawer()"" class=""px-5 py-2 rounded-xl bg-emerald-600 text-white text-xs font-bold hover:bg-emerald-700"">Send via WhatsApp Desktop</button>
      </div>
    </div>
  </div>

  <!-- Check for Updates Modal -->
  <div id=""modalCheckUpdates"" class=""hidden fixed inset-0 bg-slate-900/50 z-50 flex items-center justify-center p-4"" onclick=""if(event.target===this) closeUpdateModals()"">
    <div class=""w-full max-w-lg rounded-2xl bg-white shadow-2xl border border-slate-200 overflow-hidden"">
      <div class=""px-5 py-3.5 border-b border-slate-200 flex items-center justify-between bg-slate-50"">
        <h3 class=""text-sm font-bold text-slate-800"">&#8635; Check for Updates</h3>
        <button type=""button"" onclick=""closeUpdateModals()"" class=""px-2 py-0.5 rounded-lg border border-slate-200 text-slate-500 hover:bg-slate-100 text-xs"">&#10005;</button>
      </div>
      <div class=""p-5 space-y-4 text-xs"">
        <div class=""flex items-center justify-between bg-indigo-50 border border-indigo-100 rounded-xl px-3.5 py-2.5"">
          <span class=""text-indigo-700 font-semibold"">Current Active Version</span>
          <span id=""updCurrentVer"" class=""font-mono font-bold text-indigo-900"">10.35.0</span>
        </div>
        <div class=""flex flex-wrap items-center gap-2"">
          <button type=""button"" onclick=""checkGitHubUpdates()"" class=""px-3.5 py-2 rounded-lg bg-slate-900 text-white font-semibold hover:bg-slate-800 cursor-pointer"">Check GitHub (main)</button>
          <button type=""button"" onclick=""scanUpdateFolder()"" class=""px-3.5 py-2 rounded-lg bg-indigo-600 text-white font-semibold hover:bg-indigo-700 cursor-pointer"">Scan Folder (./update_manifest.json)</button>
          <input id=""updFileInput"" type=""file"" accept="".json"" class=""hidden"" onchange=""loadManualManifestFile(this)"" />
          <button type=""button"" onclick=""document.getElementById('updFileInput').click()"" class=""px-3.5 py-2 rounded-lg border border-slate-300 bg-white text-slate-700 font-semibold hover:bg-slate-50 cursor-pointer"">Choose .json...</button>
        </div>
        <div id=""updScanStatus"" class=""text-slate-500"">Click <b>Check GitHub</b> to pull updates from <code>seumwrathchild-dot/InterTransferTool</code>, or scan local folder.</div>
        <div id=""updGithubBox"" class=""hidden rounded-xl border border-emerald-200 bg-emerald-50/70 p-3.5 space-y-2"">
          <div class=""flex items-center justify-between"">
            <span class=""font-bold text-emerald-900"">GitHub Commit <span id=""updGhSha"" class=""font-mono""></span></span>
            <span id=""updGhDate"" class=""text-[11px] text-emerald-700""></span>
          </div>
          <div id=""updGhMsg"" class=""text-slate-700""></div>
          <div class=""flex items-center justify-between pt-1"">
            <span id=""updGhExeLabel"" class=""text-[11px] text-slate-600 font-mono""></span>
            <button type=""button"" id=""btnInstallGithubExe"" onclick=""installGitHubExe()"" class=""hidden px-3 py-1.5 rounded-lg bg-emerald-600 text-white font-bold hover:bg-emerald-700 cursor-pointer"">Update EXE &amp; Restart</button>
          </div>
        </div>
        <div id=""updPreviewBox"" class=""hidden rounded-xl border border-slate-200 bg-slate-50 p-3.5 space-y-2"">
          <div class=""flex items-center justify-between"">
            <span id=""updPrevVer"" class=""font-bold text-slate-800 text-sm""></span>
            <span id=""updPrevDate"" class=""text-[11px] text-slate-500""></span>
          </div>
          <ul id=""updPrevNotes"" class=""list-disc pl-5 text-slate-700 space-y-1""></ul>
          <div id=""updPrevCols"" class=""text-[11px] text-indigo-700 font-medium""></div>
        </div>
      </div>
      <div class=""px-5 py-3 border-t border-slate-200 bg-slate-50 flex justify-end gap-2 text-xs"">
        <button type=""button"" onclick=""closeUpdateModals()"" class=""px-4 py-1.5 rounded-lg border border-slate-300 bg-white text-slate-700 font-semibold hover:bg-slate-100"">Cancel</button>
        <button type=""button"" id=""btnInstallUpdate"" onclick=""installPendingManifest()"" disabled class=""px-4 py-1.5 rounded-lg bg-emerald-600 text-white font-bold hover:bg-emerald-700 disabled:opacity-40 cursor-pointer"">Install &amp; Apply Update</button>
      </div>
    </div>
  </div>

  <!-- Update History Modal -->
  <div id=""modalUpdateHistory"" class=""hidden fixed inset-0 bg-slate-900/50 z-50 flex items-center justify-center p-4"" onclick=""if(event.target===this) closeUpdateModals()"">
    <div class=""w-full max-w-xl rounded-2xl bg-white shadow-2xl border border-slate-200 overflow-hidden"">
      <div class=""px-5 py-3.5 border-b border-slate-200 flex items-center justify-between bg-slate-50"">
        <h3 class=""text-sm font-bold text-slate-800"">&#128220; Installed Update History</h3>
        <button type=""button"" onclick=""closeUpdateModals()"" class=""px-2 py-0.5 rounded-lg border border-slate-200 text-slate-500 hover:bg-slate-100 text-xs"">&#10005;</button>
      </div>
      <div class=""p-5 space-y-3 text-xs max-h-[65vh] overflow-y-auto"">
        <div class=""flex items-center justify-between bg-slate-100 rounded-xl px-3.5 py-2"">
          <span class=""font-semibold text-slate-600"">Active Version</span>
          <span id=""histActiveVer"" class=""font-mono font-bold text-slate-900"">10.34.0</span>
        </div>
        <div id=""histList"" class=""space-y-2.5""></div>
      </div>
      <div class=""px-5 py-3 border-t border-slate-200 bg-slate-50 flex justify-end text-xs"">
        <button type=""button"" onclick=""closeUpdateModals()"" class=""px-4 py-1.5 rounded-lg border border-slate-300 bg-white text-slate-700 font-semibold hover:bg-slate-100"">Close</button>
      </div>
    </div>
  </div>

  <script>
    let state = { rows: [], totalInter: 0, totalCanBe: 0, totalPending: 0, signedIn: false, user: '', product: 'COMPUTER', lastCalcText: '—', websBusy: false };
    let showInter = true;
    let showCanBe = true;
    let sortCol = null;
    let sortDir = 'asc';
    let pollTimer = null;

    (function initDate() {
      const d = new Date();
      const yyyy = d.getFullYear();
      const mm = String(d.getMonth() + 1).padStart(2, '0');
      const dd = String(d.getDate()).padStart(2, '0');
      document.getElementById('websDate').value = `${yyyy}-${mm}-${dd}`;
    })();

    function esc(v) {
      return String(v == null ? '' : v).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/""/g,'&quot;');
    }

    function showToast(msg, isErr) {
      const el = document.getElementById('toastPill');
      el.textContent = msg;
      el.className = isErr
        ? 'px-3 py-1 rounded-full bg-rose-50 text-rose-700 border border-rose-200 text-xs font-semibold'
        : 'px-3 py-1 rounded-full bg-emerald-50 text-emerald-700 border border-emerald-200 text-xs font-semibold';
      setTimeout(() => { el.className = 'hidden'; }, 3500);
    }

    function toggleNavGroup(id) {
      const box = document.getElementById('navGroup-' + id);
      const chev = document.getElementById('chev-' + id);
      if (!box) return;
      box.classList.toggle('hidden');
      if (chev) chev.classList.toggle('-rotate-90');
    }

    function setNav(name) {
      document.querySelectorAll('.nav-btn').forEach(b => {
        const layout = b.id === 'nav-step3' ? 'justify-between' : 'gap-2.5';
        b.className = `nav-btn w-full flex items-center ${layout} px-3 py-2 rounded-lg text-slate-400 hover:bg-slate-800 hover:text-white font-medium text-xs transition`;
      });
      const el = document.getElementById('nav-' + name);
      if (el) {
        const layout = el.id === 'nav-step3' ? 'justify-between' : 'gap-2.5';
        el.className = `nav-btn w-full flex items-center ${layout} px-3 py-2 rounded-lg bg-indigo-600/15 text-indigo-400 font-semibold text-xs transition`;
      }
      const partsWrap = document.getElementById('partsViewWrap');
      const s3Wrap = document.getElementById('step3View');
      if (partsWrap && s3Wrap) {
        if (name === 'step3') { partsWrap.classList.add('hidden'); s3Wrap.classList.remove('hidden'); }
        else { s3Wrap.classList.add('hidden'); partsWrap.classList.remove('hidden'); }
      }
    }

    function resetFilters() {
      document.getElementById('searchInput').value = '';
      showInter = true; showCanBe = true;
      updateFilterButtons();
      renderTable();
      document.getElementById('tableScroll').scrollTo({ top: 0, left: 0, behavior: 'smooth' });
    }

    function toggleFilter(kind) {
      if (kind === 'inter') showInter = !showInter;
      else showCanBe = !showCanBe;
      updateFilterButtons();
      renderTable();
    }

    function updateFilterButtons() {
      const b1 = document.getElementById('btnFilterInter');
      const b2 = document.getElementById('btnFilterCanBe');
      b1.className = showInter
        ? 'px-3 py-1.5 rounded-full border bg-indigo-600 text-white border-indigo-600 text-xs font-semibold transition flex items-center gap-1.5 cursor-pointer'
        : 'px-3 py-1.5 rounded-full border bg-slate-50 text-slate-600 border-slate-200 text-xs font-semibold transition flex items-center gap-1.5 cursor-pointer';
      b2.className = showCanBe
        ? 'px-3 py-1.5 rounded-full border bg-cyan-600 text-white border-cyan-600 text-xs font-semibold transition flex items-center gap-1.5 cursor-pointer'
        : 'px-3 py-1.5 rounded-full border bg-slate-50 text-slate-600 border-slate-200 text-xs font-semibold transition flex items-center gap-1.5 cursor-pointer';
    }

    function sortBy(col) {
      if (sortCol !== col) { sortCol = col; sortDir = 'asc'; }
      else if (sortDir === 'asc') sortDir = 'desc';
      else sortCol = null;
      renderTable();
    }

    function getFilteredRows() {
      const q = (document.getElementById('searchInput').value || '').trim().toLowerCase();
      let list = (state.rows || []).filter(r => {
        if (r.matchType === 'Inter-transfer' && !showInter) return false;
        if (r.matchType !== 'Inter-transfer' && !showCanBe) return false;
        if (!q) return true;
        return [r.center, r.serviceNo, r.customer, r.parts, r.spareCode, r.instruction, r.matchType, r.availableCsms]
          .some(v => String(v || '').toLowerCase().includes(q));
      });
      if (sortCol) {
        list = [...list].sort((a, b) => {
          const av = a[sortCol], bv = b[sortCol];
          if (typeof av === 'number' && typeof bv === 'number') return sortDir === 'asc' ? av - bv : bv - av;
          return sortDir === 'asc'
            ? String(av || '').localeCompare(String(bv || ''))
            : String(bv || '').localeCompare(String(av || ''));
        });
      }
      return list;
    }

    function durPill(v) {
      if (v == null || v === '') return '';
      if (v >= 20) return `<span class=""inline-block px-2 py-0.5 rounded-full bg-rose-100 text-rose-700 font-bold"">${v}</span>`;
      if (v >= 15) return `<span class=""inline-block px-2 py-0.5 rounded-full bg-amber-100 text-amber-700 font-bold"">${v}</span>`;
      return `<span class=""inline-block px-2 py-0.5 rounded-full bg-slate-100 text-slate-600 font-medium"">${v}</span>`;
    }

    function matchPill(t) {
      if (t === 'Inter-transfer') return `<span class=""inline-block px-2.5 py-0.5 rounded-full bg-indigo-100 text-indigo-700 font-semibold"">Inter-transfer</span>`;
      return `<span class=""inline-block px-2.5 py-0.5 rounded-full bg-cyan-100 text-cyan-700 font-semibold"">Can be Inter-transfer</span>`;
    }

    function csmCell(txt) {
      if (!txt) return '';
      if (txt === 'None (0)' || txt === 'Not in ONHAND') return `<span class=""text-slate-400 font-medium"">${esc(txt)}</span>`;
      if (txt.startsWith('Error:')) return `<span class=""text-rose-600 font-medium"">${esc(txt)}</span>`;
      return `<span class=""text-teal-700 font-semibold"">${esc(txt)}</span>`;
    }

    function renderTable() {
      const rows = getFilteredRows();
      document.getElementById('cntInter').textContent = state.totalInter || 0;
      document.getElementById('cntCanBe').textContent = state.totalCanBe || 0;
      document.getElementById('shownBadge').textContent = 'Shown: ' + rows.length;
      document.getElementById('heroSub').textContent = `${state.product} · ${(state.totalInter || 0) + (state.totalCanBe || 0)} Pending (${state.totalInter || 0} Inter-transfer · ${state.totalCanBe || 0} Can be Inter-transfer)`;
      document.getElementById('heroTotalPp').textContent = 'Total PP: ' + (state.totalPending || 0);

      const syncPill = document.getElementById('syncPill');
      const syncDot = document.getElementById('syncDot');
      const syncText = document.getElementById('syncText');
      if (state.signedIn) {
        syncPill.className = 'flex items-center gap-1.5 px-3 py-1.5 rounded-full border bg-emerald-50 text-emerald-700 border-emerald-200 text-xs font-medium';
        syncDot.className = 'w-2 h-2 rounded-full bg-emerald-500';
        syncText.textContent = 'Synced · ' + (state.lastCalcText || '—');
        document.getElementById('userPill').textContent = state.user || 'Signed in';
      } else {
        syncPill.className = 'flex items-center gap-1.5 px-3 py-1.5 rounded-full border bg-amber-50 text-amber-700 border-amber-200 text-xs font-medium';
        syncDot.className = 'w-2 h-2 rounded-full bg-amber-500';
        syncText.textContent = 'Not synced';
        document.getElementById('userPill').textContent = 'Not signed in';
      }

      document.getElementById('sidebarWebs').textContent = state.websSignedIn ? ('WEBS: ' + state.websUser) : 'WEBS: Not signed in';

      const tbody = document.getElementById('tableBody');
      if (!rows.length) {
        tbody.innerHTML = `<tr><td colspan=""16"" class=""py-12 text-center text-slate-400 text-sm"">${state.signedIn ? 'No matching rows.' : 'Sign in to Step 1 and click <b>Fetch Table</b>.'}</td></tr>`;
        return;
      }

      tbody.innerHTML = rows.map((r, i) => `
        <tr class=""hover:bg-indigo-50/40 transition-colors"">
          <td class=""py-2 px-3 text-right font-mono text-slate-500"">${i + 1}</td>
          <td class=""py-2 px-3"">${matchPill(r.matchType)}</td>
          <td class=""py-2 px-3 font-medium text-slate-800"">${esc(r.center)}</td>
          <td class=""py-2 px-3 font-mono text-slate-600"">${esc(r.serviceNo)}</td>
          <td class=""py-2 px-3 text-slate-700"">${esc(r.customer)}</td>
          <td class=""py-2 px-3 text-slate-700 max-w-[240px] whitespace-normal"">${esc(r.parts)}</td>
          <td class=""py-2 px-3 font-mono font-semibold text-slate-700"">${esc(r.spareCode)}</td>
          <td class=""py-2 px-3 text-center"">${durPill(r.srDur)}</td>
          <td class=""py-2 px-3 text-center"">${durPill(r.ppDur)}</td>
          <td class=""py-2 px-3 text-right text-slate-600"">${r.cs == null ? '' : r.cs}</td>
          <td class=""py-2 px-3 text-right text-slate-600"">${r.rm == null ? '' : r.rm}</td>
          <td class=""py-2 px-3 text-right font-semibold text-slate-700"">${r.ns == null ? '' : r.ns}</td>
          <td class=""py-2 px-3 text-right text-slate-600"">${r.sstock == null ? '' : r.sstock}</td>
          <td class=""py-2 px-3 text-slate-600"">${esc(r.instruction)}</td>
          <td class=""py-2 px-3 whitespace-normal min-w-[300px]"">${csmCell(r.availableCsms)}</td>
          <td class=""py-2 px-3 font-semibold text-indigo-700 whitespace-normal min-w-[140px]"">${esc(r.physicalQty || '—')}</td>
        </tr>
      `).join('');
    }

    function pickerQuery() {
      const minQty = Math.max(1, parseInt(document.getElementById('minQty').value || '1', 10));
      const maxCsms = parseInt(document.getElementById('maxCsms').value || '0', 10);
      return `minQty=${minQty}&maxCsms=${maxCsms}`;
    }

    async function onPickerChange() {
      const r = await fetch('/api/state?' + pickerQuery());
      const data = await r.json();
      if (data.ok) { state = data; renderTable(); }
    }

    async function fetchStep1() {
      const btn = document.getElementById('btnFetch');
      const st = document.getElementById('s1Status');
      btn.disabled = true; btn.textContent = 'Fetching...';
      st.textContent = 'Loading...';
      try {
        const res = await fetch('/api/step1/fetch', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            username: document.getElementById('csmUser').value,
            password: document.getElementById('csmPass').value,
            product: document.getElementById('csmProduct').value,
            minQty: parseInt(document.getElementById('minQty').value || '1', 10),
            maxCsms: parseInt(document.getElementById('maxCsms').value || '0', 10)
          })
        });
        const data = await res.json();
        if (!data.ok) throw new Error(data.error || 'Step 1 failed');
        state = data;
        st.textContent = `Loaded ${(data.totalInter || 0) + (data.totalCanBe || 0)} rows`;
        renderTable();
        showToast('Step 1 synced');
      } catch (e) {
        st.textContent = 'Error';
        showToast(e.message, true);
      } finally {
        btn.disabled = false; btn.textContent = 'Fetch Table';
      }
    }

    async function signOutStep1() {
      const res = await fetch('/api/step1/signout', { method: 'POST' });
      state = await res.json();
      document.getElementById('s1Status').textContent = 'Signed out';
      renderTable();
    }

    async function checkStep2() {
      const btn = document.getElementById('btnWebs');
      const cancelBtn = document.getElementById('btnCancelWebs');
      const st = document.getElementById('s2Status');
      btn.disabled = true; cancelBtn.classList.remove('hidden');
      st.textContent = 'Starting...';
      try {
        const res = await fetch('/api/step2/check', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            websUser: document.getElementById('websUser').value,
            websPass: document.getElementById('websPass').value,
            date: document.getElementById('websDate').value
          })
        });
        const data = await res.json();
        if (!data.ok) throw new Error(data.error || 'Step 2 failed');
        startPolling();
      } catch (e) {
        btn.disabled = false; cancelBtn.classList.add('hidden');
        st.textContent = 'Error';
        showToast(e.message, true);
      }
    }

    function startPolling() {
      if (pollTimer) clearInterval(pollTimer);
      pollTimer = setInterval(async () => {
        try {
          const res = await fetch('/api/step2/status?' + pickerQuery());
          const data = await res.json();
          state = data;
          document.getElementById('s2Status').textContent = data.websMessage || 'Working...';
          renderTable();
          if (!data.websBusy) {
            clearInterval(pollTimer); pollTimer = null;
            document.getElementById('btnWebs').disabled = false;
            document.getElementById('btnCancelWebs').classList.add('hidden');
            if (data.websError) showToast(data.websError, true);
            else showToast(data.websMessage || 'WEBS check complete');
          }
        } catch {}
      }, 600);
    }

    async function cancelStep2() {
      await fetch('/api/step2/cancel', { method: 'POST' });
    }

    async function signOutStep2() {
      const res = await fetch('/api/step2/signout', { method: 'POST' });
      state = await res.json();
      document.getElementById('s2Status').textContent = 'Signed out';
      renderTable();
    }

    function exportCsv() {
      const q = encodeURIComponent(document.getElementById('searchInput').value || '');
      window.location.href = `/api/export-csv?showInter=${showInter?1:0}&showCanBe=${showCanBe?1:0}&${pickerQuery()}&q=${q}`;
    }

    async function copyTable() {
      const rows = getFilteredRows();
      const headers = ['SL','Match Type','Service Center','Service No','Customer Name','Parts Name','Spare Code','SR Duration','PP Duration','CS','RM','NS','S.Stock','Instruction','Available CSMs'];
      const lines = [headers.join('\t')];
      rows.forEach((r, i) => {
        lines.push([
          i + 1, r.matchType, r.center, r.serviceNo, r.customer, r.parts, r.spareCode,
          r.srDur ?? '', r.ppDur ?? '', r.cs ?? '', r.rm ?? '', r.ns ?? '', r.sstock ?? '',
          r.instruction, r.availableCsms || ''
        ].map(v => String(v).replace(/[\t\r\n]/g, ' ')).join('\t'));
      });
      await navigator.clipboard.writeText(lines.join('\n'));
      showToast(`Copied ${rows.length} rows to clipboard`);
    }

    async function shutdownApp() {
      try { await fetch('/api/shutdown', { method: 'POST' }); } catch {}
      window.close();
    }

    let s3State = { groups: [], headers: [], contactsCount: 0, fileName: '', busy: false, statusMsg: 'Ready', rxBusy: false, rxStatusMsg: 'Ready', rxLogs: [], firstSentAt: '' };
    let s3DrawerKey = null;
    let s3PollTimer = null;
    let s3RxPollTimer = null;
    let s3RxUserEditedFrom = false;
    let s3RxUserEditedTo = false;

    function toHtmlDateTimeLocal(d) {
      const yyyy = d.getFullYear();
      const mm = String(d.getMonth() + 1).padStart(2, '0');
      const dd = String(d.getDate()).padStart(2, '0');
      const hh = String(d.getHours()).padStart(2, '0');
      const mi = String(d.getMinutes()).padStart(2, '0');
      return `${yyyy}-${mm}-${dd}T${hh}:${mi}`;
    }

    (function initS3RxDates() {
      const now = new Date();
      const from = new Date(now.getTime() - 3 * 60 * 60 * 1000);
      const fromEl = document.getElementById('s3RxFrom');
      const toEl = document.getElementById('s3RxTo');
      if (fromEl) fromEl.value = toHtmlDateTimeLocal(from);
      if (toEl) toEl.value = toHtmlDateTimeLocal(now);
    })();

    async function loadStep3() {
      const r = await fetch('/api/step3/groups?' + pickerQuery());
      const data = await r.json();
      if (data.ok) { s3State = data; renderStep3(); }
    }

    function fillS3Select(id, headers, selected) {
      const el = document.getElementById(id);
      if (!el) return;
      el.innerHTML = (headers || []).map(h => `<option value=""${esc(h)}"" ${h === selected ? 'selected' : ''}>${esc(h)}</option>`).join('');
    }

    let s3ColLayout = [];
    let s3DraggedColId = null;
    let s3UpdateState = { activeVersion: '10.34.0', installedUpdates: [], columnLayout: [], newColumns: [] };
    let s3PendingManifest = null;
    let s3AppliedScripts = {};

    const s3BaseColumns = [
      { id: 'csm', label: 'CSM / MANAGER', width: 176, minWidth: 120, filterType: 'text', filterId: 's3ColFilterCsm', placeholder: 'Filter CSM, Manager, Mobile...' },
      { id: 'repliedSms', label: 'REPLIED SMS', width: 200, minWidth: 130, filterType: 'text', filterId: 's3ColFilterReplied', placeholder: 'Filter replies...' },
      { id: 'part', label: 'PARTS TO CHECK', width: 260, minWidth: 160, filterType: 'part', filterId: 's3ColFilterPart', placeholder: 'Filter Spare Name or Code...' },
      { id: 'dest', label: 'DESTINATION CSM (QTY)', width: 220, minWidth: 140, filterType: 'text', filterId: 's3ColFilterDest', placeholder: 'Filter Destination CSM...' },
      { id: 'status', label: 'STATUS', width: 112, minWidth: 90, filterType: 'status', filterId: 's3ColFilterStatus', align: 'center' },
      { id: 'physical', label: 'PHYSICAL STATUS', width: 136, minWidth: 105, filterType: 'physical', filterId: 's3ColFilterPhysical' },
      { id: 'actions', label: 'ACTIONS', width: 112, minWidth: 96, filterType: 'badge', align: 'center' }
    ];

    function getActiveS3Columns() {
      const extraCols = (s3UpdateState.newColumns || []).map(c => ({
        id: c.id || ('ext_' + (c.label || 'col')),
        label: String(c.label || c.id || 'NEW').toUpperCase(),
        width: Number(c.width) || 140,
        minWidth: 90,
        filterType: 'none',
        defaultValue: c.defaultValue || '—',
        isExtra: true
      }));
      const allCols = s3BaseColumns.concat(extraCols);
      const layout = (s3ColLayout && s3ColLayout.length) ? s3ColLayout : (s3UpdateState.columnLayout || []);
      if (!layout.length) return allCols;
      const byId = {};
      allCols.forEach(c => { byId[c.id] = Object.assign({}, c); });
      const ordered = [];
      layout.forEach(item => {
        if (byId[item.id]) {
          if (item.width) byId[item.id].width = Math.max(byId[item.id].minWidth || 80, Number(item.width));
          ordered.push(byId[item.id]);
          delete byId[item.id];
        }
      });
      allCols.forEach(c => { if (byId[c.id]) ordered.push(byId[c.id]); });
      return ordered;
    }

    function clearS3ColumnFilters() {
      const ids = ['searchInput', 's3ColFilterCsm', 's3ColFilterReplied', 's3ColFilterPart', 's3ColFilterDest'];
      ids.forEach(id => { const el = document.getElementById(id); if (el) el.value = ''; });
      const selEl = document.getElementById('s3ColFilterSelected');
      if (selEl) selEl.value = 'ALL';
      const stEl = document.getElementById('s3ColFilterStatus');
      if (stEl) stEl.value = 'ALL';
      const phEl = document.getElementById('s3ColFilterPhysical');
      if (phEl) phEl.value = 'ALL';
      renderTable();
      renderStep3();
    }

    function resetS3Columns() {
      s3ColLayout = [];
      s3UpdateState.columnLayout = [];
      renderStep3();
      saveAppState(true);
    }

    function readS3FilterValues() {
      const getV = id => { const el = document.getElementById(id); return el ? el.value : null; };
      return {
        csm: getV('s3ColFilterCsm') || '',
        replied: getV('s3ColFilterReplied') || '',
        part: getV('s3ColFilterPart') || '',
        selected: getV('s3ColFilterSelected') || 'ALL',
        dest: getV('s3ColFilterDest') || '',
        status: getV('s3ColFilterStatus') || 'ALL',
        physical: getV('s3ColFilterPhysical') || 'ALL'
      };
    }

    function renderS3ColGroupAndHeader(cols, fv) {
      const cg = document.getElementById('s3ColGroup');
      const thead = document.getElementById('s3TableHead');
      if (!cg || !thead) return;
      cg.innerHTML = cols.map(c => `<col data-col-id=""${c.id}"" style=""width:${c.width}px"" />`).join('');

      const titleCells = cols.map((c, idx) => {
        const alignCls = c.align === 'center' ? 'text-center' : '';
        const borderCls = idx < cols.length - 1 ? 'border-r border-slate-200' : '';
        return `<th draggable=""true"" data-col-id=""${c.id}"" ondragstart=""onS3ColDragStart(event, '${c.id}')"" ondragover=""onS3ColDragOver(event)"" ondrop=""onS3ColDrop(event, '${c.id}')"" class=""relative px-3 pt-1.5 pb-0.5 ${borderCls} ${alignCls} cursor-grab select-none"" title=""Drag to reorder or drag right edge to resize"">${esc(c.label)}<div class=""col-resizer"" onmousedown=""startS3ColResize(event, '${c.id}')""></div></th>`;
      }).join('');

      const filterCells = cols.map((c, idx) => {
        const borderCls = idx < cols.length - 1 ? 'border-r border-slate-200' : '';
        let inner = '';
        if (c.filterType === 'text') {
          const val = c.id === 'csm' ? fv.csm : (c.id === 'repliedSms' ? fv.replied : fv.dest);
          inner = `<input id=""${c.filterId}"" type=""text"" value=""${esc(val)}"" placeholder=""${esc(c.placeholder)}"" oninput=""renderStep3()"" class=""w-full rounded border border-slate-300 bg-white px-2 py-0.5 text-[11px] text-slate-700 focus:border-indigo-500 focus:outline-none"" />`;
        } else if (c.filterType === 'part') {
          inner = `<div class=""flex items-center gap-1""><input id=""s3ColFilterPart"" type=""text"" value=""${esc(fv.part)}"" placeholder=""Filter Spare Name or Code..."" oninput=""renderStep3()"" class=""w-full rounded border border-slate-300 bg-white px-2 py-0.5 text-[11px] text-slate-700 focus:border-indigo-500 focus:outline-none"" /><select id=""s3ColFilterSelected"" onchange=""renderStep3()"" class=""rounded border border-slate-300 bg-white px-1 py-0.5 text-[11px] text-slate-700 focus:border-indigo-500 focus:outline-none""><option value=""ALL"" ${fv.selected==='ALL'?'selected':''}>&#9745; All</option><option value=""CHECKED"" ${fv.selected==='CHECKED'?'selected':''}>Checked</option><option value=""UNCHECKED"" ${fv.selected==='UNCHECKED'?'selected':''}>Unchecked</option></select></div>`;
        } else if (c.filterType === 'status') {
          inner = `<select id=""s3ColFilterStatus"" onchange=""renderStep3()"" class=""w-full rounded border border-slate-300 bg-white px-1.5 py-0.5 text-[11px] text-slate-700 focus:border-indigo-500 focus:outline-none""><option value=""ALL"" ${fv.status==='ALL'?'selected':''}>All Status</option><option value=""Pending"" ${fv.status==='Pending'?'selected':''}>Pending</option><option value=""Opened"" ${fv.status==='Opened'?'selected':''}>Opened</option><option value=""Sent"" ${fv.status==='Sent'?'selected':''}>Sent</option><option value=""Replied"" ${fv.status==='Replied'?'selected':''}>Replied</option></select>`;
        } else if (c.filterType === 'physical') {
          inner = `<select id=""s3ColFilterPhysical"" onchange=""renderStep3()"" class=""w-full rounded border border-slate-300 bg-white px-1.5 py-0.5 text-[11px] text-slate-700 focus:border-indigo-500 focus:outline-none""><option value=""ALL"" ${fv.physical==='ALL'?'selected':''}>All Qty</option><option value=""pending"" ${fv.physical==='pending'?'selected':''}>Pending</option><option value=""AVAILABLE"" ${fv.physical==='AVAILABLE'?'selected':''}>Available (&gt; 0)</option><option value=""ZERO"" ${fv.physical==='ZERO'?'selected':''}>0 Available</option></select>`;
        } else if (c.filterType === 'badge') {
          inner = `<span id=""s3VisibleCountBadge"" class=""inline-block rounded bg-slate-200 px-1.5 py-0.5 text-[10px] font-semibold text-slate-700"">0 rows</span>`;
        }
        return `<th class=""px-2 py-1 ${borderCls} font-normal ${c.align==='center'?'text-center':''}"">${inner}</th>`;
      }).join('');

      thead.innerHTML = `<tr class=""header-titles text-[11px] font-bold uppercase text-slate-600"">${titleCells}</tr><tr class=""header-filters"">${filterCells}</tr>`;
    }

    function onS3ColDragStart(e, colId) {
      if (e.target && e.target.classList && e.target.classList.contains('col-resizer')) { e.preventDefault(); return; }
      s3DraggedColId = colId;
      if (e.dataTransfer) e.dataTransfer.effectAllowed = 'move';
    }

    function onS3ColDragOver(e) {
      e.preventDefault();
      if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
    }

    function onS3ColDrop(e, targetColId) {
      e.preventDefault();
      if (!s3DraggedColId || s3DraggedColId === targetColId) return;
      const cols = getActiveS3Columns();
      const fromIdx = cols.findIndex(c => c.id === s3DraggedColId);
      const toIdx = cols.findIndex(c => c.id === targetColId);
      if (fromIdx < 0 || toIdx < 0) return;
      const moved = cols.splice(fromIdx, 1)[0];
      cols.splice(toIdx, 0, moved);
      s3ColLayout = cols.map(c => ({ id: c.id, width: c.width }));
      s3DraggedColId = null;
      renderStep3();
      saveAppState(true);
    }

    function startS3ColResize(e, colId) {
      e.stopPropagation();
      e.preventDefault();
      const cols = getActiveS3Columns();
      const col = cols.find(c => c.id === colId);
      if (!col) return;
      const startX = e.clientX;
      const startW = col.width;
      const colEl = document.querySelector(`#s3ColGroup col[data-col-id=""${colId}""]`);
      function onMove(ev) {
        const w = Math.max(col.minWidth || 80, startW + (ev.clientX - startX));
        col.width = w;
        if (colEl) colEl.style.width = w + 'px';
      }
      function onUp() {
        document.removeEventListener('mousemove', onMove);
        document.removeEventListener('mouseup', onUp);
        s3ColLayout = cols.map(c => ({ id: c.id, width: c.width }));
        saveAppState(true);
      }
      document.addEventListener('mousemove', onMove);
      document.addEventListener('mouseup', onUp);
    }

    function syncS3CsmCheckbox(csmIdx) {
      const cb = document.getElementById(`s3-csm-cb-${csmIdx}`);
      if (!cb) return;
      const g = (s3State.groups || [])[csmIdx];
      const parts = (g && g.parts) ? g.parts : [];
      const checkedCount = parts.filter(p => p.selected).length;
      if (checkedCount === 0) {
        cb.checked = false;
        cb.indeterminate = false;
      } else if (checkedCount === parts.length) {
        cb.checked = true;
        cb.indeterminate = false;
      } else {
        cb.checked = false;
        cb.indeterminate = true;
      }
    }

    function updateS3Counters() {
      const groups = s3State.groups || [];
      let sent = 0, selectedParts = 0, replied = 0, available = 0;
      groups.forEach(g => {
        if (g.sendStatus === 'Sent' || g.sendStatus === 'Opened') sent++;
        (g.parts || []).forEach(p => {
          if (p.selected) selectedParts++;
          if ((p.capturedReplies || []).length > 0) replied++;
          if (p.physicalAvailQty && p.physicalAvailQty !== 'pending' && parseInt(p.physicalAvailQty, 10) > 0) {
            available++;
          }
        });
      });
      document.getElementById('navStep3Badge').textContent = groups.length;
      document.getElementById('s3TotalCsms').textContent = groups.length;
      document.getElementById('s3SentCount').textContent = sent;
      document.getElementById('s3SelectedParts').textContent = selectedParts;
      document.getElementById('s3RepliedCount').textContent = replied;
      document.getElementById('s3AvailCount').textContent = available;
    }

    function renderStep3() {
      const groups = s3State.groups || [];
      if (s3State.updateState) {
        s3UpdateState = s3State.updateState;
        if (!s3ColLayout.length && (s3UpdateState.columnLayout || []).length) s3ColLayout = s3UpdateState.columnLayout;
        updateSidebarVersionUI();
        applyInstalledPatchScripts();
      }
      updateS3Counters();
      document.getElementById('s3ContactMeta').textContent = s3State.contactsCount > 0 ? `${s3State.contactsCount} contacts (${s3State.fileName})` : 'No contacts loaded';
      document.getElementById('s3BulkStatus').textContent = s3State.statusMsg || 'Ready';

      const rxStatusEl = document.getElementById('s3RxStatus');
      if (rxStatusEl) rxStatusEl.textContent = s3State.rxStatusMsg || 'Ready';
      if (s3State.firstSentAt && !s3RxUserEditedFrom) {
        const fromEl = document.getElementById('s3RxFrom');
        if (fromEl) fromEl.value = s3State.firstSentAt;
      }
      const rxLogEl = document.getElementById('s3RxLog');
      if (rxLogEl) {
        const logs = s3State.rxLogs || [];
        if (logs.length > 0) {
          rxLogEl.classList.remove('hidden');
          rxLogEl.textContent = logs.join('\n');
          rxLogEl.scrollTop = rxLogEl.scrollHeight;
        } else {
          rxLogEl.classList.add('hidden');
          rxLogEl.textContent = '';
        }
      }

      fillS3Select('s3CsmCol', s3State.headers, s3State.csmCol);
      fillS3Select('s3NameCol', s3State.headers, s3State.nameCol);
      fillS3Select('s3PhoneCol', s3State.headers, s3State.phoneCol);

      const activeId = document.activeElement ? document.activeElement.id : '';
      const activePos = (document.activeElement && typeof document.activeElement.selectionStart === 'number') ? document.activeElement.selectionStart : null;
      const fv = readS3FilterValues();
      const cols = getActiveS3Columns();
      renderS3ColGroupAndHeader(cols, fv);
      if (activeId && activeId.indexOf('s3ColFilter') === 0) {
        const el = document.getElementById(activeId);
        if (el) { el.focus(); if (activePos !== null && el.setSelectionRange) el.setSelectionRange(activePos, activePos); }
      }

      const wrap = document.getElementById('s3TableWrap');
      const prevScroll = wrap ? wrap.scrollTop : 0;
      const tbody = document.getElementById('s3TableBody');

      if (!groups.length) {
        tbody.innerHTML = `<tr><td colspan=""${cols.length}"" class=""py-12 text-center text-slate-400"">Run Step 1 &amp; Step 2 first to see CSMs to contact.</td></tr>`;
        const cntB = document.getElementById('s3VisibleCountBadge');
        if (cntB) cntB.textContent = '0 rows';
        return;
      }

      const globalQ = ((document.getElementById('searchInput') || {}).value || '').toLowerCase().trim();
      const csmQ = fv.csm.toLowerCase().trim();
      const repQ = fv.replied.toLowerCase().trim();
      const partQ = fv.part.toLowerCase().trim();
      const selFilter = fv.selected;
      const destQ = fv.dest.toLowerCase().trim();
      const statusFilter = fv.status;
      const physFilter = fv.physical;

      let totalVisibleRows = 0;
      const visibleGroupIndices = [];
      const htmlChunks = [];

      groups.forEach((g, csmIdx) => {
        if (csmQ) {
          const csmHay = `${g.csmDisplay || ''} ${g.officerName || ''} ${g.phone || ''}`.toLowerCase();
          if (!csmHay.includes(csmQ)) return;
        }

        const rawParts = (g.parts && g.parts.length) ? g.parts : [{ spareCode: '', partsName: '—', netQty: 1, totalReqQty: 1, destSummary: '—', selected: g.selected, rowStatus: g.sendStatus || 'Pending', physicalAvailQty: 'pending', capturedReplies: [] }];
        const allReplies = [];
        const seenRep = {};
        rawParts.forEach(rp => {
          (rp.capturedReplies || []).forEach(r => {
            const txt = (r && r.text) ? String(r.text).trim() : '';
            if (txt && !seenRep[txt]) { seenRep[txt] = true; allReplies.push(r); }
          });
        });
        const csmReplyHay = allReplies.map(r => r.text || '').join(' | ').toLowerCase();
        if (repQ && !csmReplyHay.includes(repQ)) return;

        const filteredParts = rawParts.filter(p => {
          const destText = p.destSummary || '';
          const rowSt = p.rowStatus || g.sendStatus || 'Pending';
          const physVal = p.physicalAvailQty || 'pending';

          if (globalQ) {
            const hay = `${g.csmDisplay || ''} ${g.officerName || ''} ${g.phone || ''} ${csmReplyHay} ${p.partsName || ''} ${p.spareCode || ''} ${destText}`.toLowerCase();
            if (!hay.includes(globalQ)) return false;
          }
          if (partQ && !`${p.partsName || ''} ${p.spareCode || ''}`.toLowerCase().includes(partQ)) return false;
          if (selFilter === 'CHECKED' && !p.selected) return false;
          if (selFilter === 'UNCHECKED' && p.selected) return false;
          if (destQ && !destText.toLowerCase().includes(destQ)) return false;
          if (statusFilter !== 'ALL' && rowSt !== statusFilter) return false;
          if (physFilter === 'pending' && physVal !== 'pending') return false;
          if (physFilter === 'AVAILABLE' && (physVal === 'pending' || Number(physVal) <= 0)) return false;
          if (physFilter === 'ZERO' && physVal !== '0') return false;
          return true;
        });

        if (filteredParts.length === 0) return;
        visibleGroupIndices.push(csmIdx);
        totalVisibleRows += filteredParts.length;

        const span = filteredParts.length;
        filteredParts.forEach((p, idx) => {
          const isFirst = idx === 0;
          const isLast = idx === span - 1;
          const rowBorder = isLast ? 'border-b-2 border-slate-300' : 'border-b border-slate-100';
          const rowSt = p.rowStatus || g.sendStatus || 'Pending';
          const stCls = (rowSt === 'Sent' || rowSt === 'Replied')
            ? 'bg-emerald-50 border border-emerald-200 text-emerald-700'
            : (rowSt === 'Opened'
                ? 'bg-blue-50 border border-blue-200 text-blue-700'
                : 'bg-amber-50 border border-amber-200 text-amber-700');

          const maxQty = Math.min(50, Math.max(1, parseInt(p.netQty || '1', 10) || 1, parseInt(p.totalReqQty || '1', 10) || 1));
          const curVal = p.physicalAvailQty || 'pending';
          let opts = `<option value=""pending"" ${curVal === 'pending' ? 'selected' : ''}>Pending</option>`;
          for (let q = 0; q <= maxQty; q++) {
            const qStr = String(q);
            opts += `<option value=""${qStr}"" ${curVal === qStr ? 'selected' : ''}>${q} Avail.</option>`;
          }

          const cellHtml = cols.map((col, colIdx) => {
            const borderCls = colIdx < cols.length - 1 ? 'border-r border-slate-200' : '';
            if (col.id === 'csm') {
              if (!isFirst) return '';
              return `<td rowspan=""${span}"" class=""px-3 py-2 ${borderCls} align-top bg-white""><div class=""sticky-csm-cell flex items-start gap-2 py-0.5""><input id=""s3-csm-cb-${csmIdx}"" type=""checkbox"" onchange=""toggleS3CsmGroup('${esc(g.canonicalKey)}', ${csmIdx}, this.checked)"" class=""mt-0.5 h-3.5 w-3.5 shrink-0 rounded border-slate-300 text-indigo-600 cursor-pointer"" /><div class=""min-w-0 cursor-pointer"" onclick=""openS3Drawer('${esc(g.canonicalKey)}')""><div class=""font-bold text-slate-900 leading-tight"">${esc(g.csmDisplay)}</div><div class=""text-slate-700 text-[11px] leading-tight mt-0.5"">${esc(g.officerName || '—')}</div><div class=""font-mono text-[11px] text-slate-500 leading-tight mt-0.5"">${esc(g.phone || '—')}</div></div></div></td>`;
            }
            if (col.id === 'repliedSms') {
              if (!isFirst) return '';
              const repBody = allReplies.length
                ? allReplies.map(r => `<div class=""text-[11px] text-indigo-800 bg-indigo-50 border border-indigo-100 rounded px-1.5 py-1 mb-1 whitespace-normal break-words"">${r.time ? '<span class=""text-[10px] text-slate-400 mr-1"">' + esc(r.time) + '</span>' : ''}${esc(r.text)}</div>`).join('')
                : '<span class=""text-slate-400"">—</span>';
              return `<td rowspan=""${span}"" class=""px-3 py-2 ${borderCls} align-top bg-white cursor-pointer"" onclick=""openS3Drawer('${esc(g.canonicalKey)}')""><div class=""sticky-csm-cell py-0.5 max-h-36 overflow-y-auto"">${repBody}</div></td>`;
            }
            if (col.id === 'part') {
              return `<td class=""px-3 py-1.5 ${borderCls}"" title=""${esc(p.partsName)} (${esc(p.spareCode)})""><div class=""flex items-start gap-2""><input type=""checkbox"" ${p.selected ? 'checked' : ''} data-csm-idx=""${csmIdx}"" onchange=""updateS3Part('${esc(g.canonicalKey)}', '${esc(p.spareCode)}', ${csmIdx}, {selected: this.checked})"" class=""mt-0.5 h-3.5 w-3.5 shrink-0 rounded border-slate-300 text-indigo-600 cursor-pointer"" /><div class=""line-clamp-2 font-medium text-slate-800 cursor-pointer"" onclick=""openS3Drawer('${esc(g.canonicalKey)}')"">${esc(p.partsName)} <span class=""font-bold text-indigo-600"">(${esc(p.spareCode)})</span></div></div></td>`;
            }
            if (col.id === 'dest') {
              return `<td class=""px-3 py-1.5 ${borderCls} text-slate-600"">${esc(p.destSummary || '—')}</td>`;
            }
            if (col.id === 'status') {
              return `<td class=""px-3 py-1.5 ${borderCls} text-center""><span class=""inline-block rounded-full px-2 py-0.5 text-[11px] font-semibold ${stCls}"">${esc(rowSt)}${isFirst && g.sentAtDisplay ? ' (' + esc(g.sentAtDisplay) + ')' : ''}</span></td>`;
            }
            if (col.id === 'physical') {
              return `<td class=""px-3 py-1.5 ${borderCls}""><select onchange=""updateS3Part('${esc(g.canonicalKey)}', '${esc(p.spareCode)}', ${csmIdx}, {physicalAvailQty: this.value})"" class=""w-full rounded border border-slate-300 bg-white px-2 py-1 text-[11px] font-medium text-slate-700 focus:border-indigo-500 focus:outline-none"">${opts}</select></td>`;
            }
            if (col.id === 'actions') {
              if (!isFirst) return '';
              return `<td rowspan=""${span}"" class=""px-3 py-2 ${borderCls} align-top text-center bg-white""><div class=""sticky-csm-cell inline-flex items-center gap-1.5 py-0.5""><button type=""button"" onclick=""openS3Drawer('${esc(g.canonicalKey)}')"" class=""rounded border border-slate-300 bg-white px-2 py-1 text-[11px] font-semibold text-slate-700 hover:bg-slate-100 cursor-pointer"">SMS</button><button type=""button"" onclick=""sendOneStep3('${esc(g.canonicalKey)}')"" class=""rounded bg-emerald-600 px-2.5 py-1 text-[11px] font-semibold text-white hover:bg-emerald-700 cursor-pointer"">Send</button></div></td>`;
            }
            return `<td class=""px-3 py-1.5 ${borderCls} text-slate-500"">${esc(col.defaultValue || '—')}</td>`;
          }).join('');

          htmlChunks.push(`<tr class=""hover:bg-slate-50 ${rowBorder}"">${cellHtml}</tr>`);
        });
      });

      tbody.innerHTML = htmlChunks.length ? htmlChunks.join('') : `<tr><td colspan=""${cols.length}"" class=""py-12 text-center text-slate-400"">No rows match the active column filters.</td></tr>`;
      visibleGroupIndices.forEach(idx => syncS3CsmCheckbox(idx));
      const cntB = document.getElementById('s3VisibleCountBadge');
      if (cntB) cntB.textContent = `${totalVisibleRows} rows`;
      if (wrap) wrap.scrollTop = prevScroll;
      if (s3DrawerKey) renderS3DrawerReplies(s3DrawerKey);
    }

    function importStep3File(input) {
      const file = input.files && input.files[0];
      if (!file) return;
      const reader = new FileReader();
      reader.onload = async function() {
        const b64 = reader.result.split(',')[1] || '';
        const r = await fetch('/api/step3/import-contacts', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify({ fileName: file.name, base64: b64 }) });
        const data = await r.json();
        if (data.ok) { s3State = data; renderStep3(); showToast('Imported ' + data.contactsCount + ' contacts'); }
      };
      reader.readAsDataURL(file);
    }

    async function remapStep3Cols() {
      const body = { csmCol: document.getElementById('s3CsmCol').value, nameCol: document.getElementById('s3NameCol').value, phoneCol: document.getElementById('s3PhoneCol').value };
      const r = await fetch('/api/step3/remap-columns', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify(body) });
      const data = await r.json();
      if (data.ok) { s3State = data; renderStep3(); }
    }

    async function clearStep3Contacts() {
      const r = await fetch('/api/step3/clear-contacts', { method: 'POST', headers: {'Content-Type':'application/json'}, body: '{}' });
      const data = await r.json();
      if (data.ok) { s3State = data; renderStep3(); }
    }

    async function updateS3Field(key, patch) {
      patch.canonicalKey = key;
      await fetch('/api/step3/update-group', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify(patch) });
      if (patch.replyStatus) loadStep3();
    }

    async function toggleS3CsmGroup(key, csmIdx, checked) {
      const g = (s3State.groups || []).find(x => x.canonicalKey === key);
      if (g && g.parts) {
        g.parts.forEach(p => { p.selected = checked; });
        g.selected = checked;
      }
      document.querySelectorAll(`input[data-csm-idx=""${csmIdx}""]`).forEach(cb => { cb.checked = checked; });
      syncS3CsmCheckbox(csmIdx);
      updateS3Counters();

      const r = await fetch('/api/step3/toggle-csm-parts', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify({ canonicalKey: key, selected: checked }) });
      const data = await r.json();
      if (data.ok && g) {
        g.message = data.updatedMessage || '';
        if (s3DrawerKey === key) {
          document.getElementById('s3DMsg').value = g.message;
          renderS3DrawerParts(g);
        }
      }
      if (((document.getElementById('s3ColFilterSelected') || {}).value || 'ALL') !== 'ALL') {
        renderStep3();
      }
    }

    async function updateS3Part(key, spareCode, csmIdx, patch) {
      const g = (s3State.groups || []).find(x => x.canonicalKey === key);
      if (g && g.parts) {
        const p = g.parts.find(x => x.spareCode === spareCode);
        if (p) {
          if (patch.selected !== undefined) p.selected = patch.selected;
          if (patch.physicalAvailQty !== undefined) p.physicalAvailQty = patch.physicalAvailQty;
        }
        g.selected = g.parts.some(x => x.selected);
      }
      syncS3CsmCheckbox(csmIdx);
      updateS3Counters();

      patch.canonicalKey = key;
      patch.spareCode = spareCode;
      const r = await fetch('/api/step3/update-part', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify(patch) });
      const data = await r.json();
      if (data.ok && g && patch.selected !== undefined) {
        g.message = data.updatedMessage || '';
        if (s3DrawerKey === key) {
          document.getElementById('s3DMsg').value = g.message;
          renderS3DrawerParts(g);
        }
      }
      const selF = ((document.getElementById('s3ColFilterSelected') || {}).value || 'ALL');
      const phyF = ((document.getElementById('s3ColFilterPhysical') || {}).value || 'ALL');
      if ((patch.selected !== undefined && selF !== 'ALL') || (patch.physicalAvailQty !== undefined && phyF !== 'ALL')) {
        renderStep3();
      }
      if (patch.physicalAvailQty !== undefined) {
        onPickerChange();
      }
    }

    async function sendOneStep3(key) {
      const autoEnter = document.getElementById('s3AutoEnter').checked;
      const loadWaitSec = parseInt(document.getElementById('s3LoadWait').value || '5', 10);
      const r = await fetch('/api/step3/send-one', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify({ canonicalKey: key, autoEnter, loadWaitSec }) });
      const data = await r.json();
      if (data.ok) { s3State = data; renderStep3(); } else { alert(data.error || 'Send failed'); }
    }

    async function startStep3Bulk() {
      const autoEnter = document.getElementById('s3AutoEnter').checked;
      const loadWaitSec = parseInt(document.getElementById('s3LoadWait').value || '5', 10);
      const gapSec = parseInt(document.getElementById('s3GapSec').value || '6', 10);
      const r = await fetch('/api/step3/bulk-start', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify({ autoEnter, loadWaitSec, gapSec }) });
      const data = await r.json();
      if (data.ok) {
        s3State = data; renderStep3();
        if (s3PollTimer) clearInterval(s3PollTimer);
        s3PollTimer = setInterval(async () => {
          await loadStep3();
          if (!s3State.busy) { clearInterval(s3PollTimer); s3PollTimer = null; }
        }, 1500);
      }
    }

    async function stopStep3Bulk() {
      await fetch('/api/step3/bulk-stop', { method: 'POST', headers: {'Content-Type':'application/json'}, body: '{}' });
      loadStep3();
    }

    async function selectAllStep3(sel) {
      const r = await fetch('/api/step3/select-all', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify({ selected: sel }) });
      const data = await r.json();
      if (data.ok) { s3State = data; renderStep3(); }
    }

    function renderS3DrawerReplies(key) {
      const g = (s3State.groups || []).find(x => x.canonicalKey === key);
      const box = document.getElementById('s3DReplies');
      if (!box) return;
      const reps = (g && g.capturedReplies) ? g.capturedReplies : [];
      if (!reps.length) {
        box.innerHTML = '<div class=""p-3 rounded-xl border border-dashed border-slate-200 text-xs text-slate-400"">No captured replies yet.</div>';
        return;
      }
      box.innerHTML = reps.map(r => `
        <div class=""p-2.5 rounded-xl border ${r.incoming ? 'border-indigo-100 bg-indigo-50/50' : 'border-slate-200 bg-slate-50'} text-xs"">
          <div class=""flex items-center justify-between text-[10px] text-slate-500 mb-1"">
            <span class=""font-bold ${r.incoming ? 'text-indigo-700' : 'text-slate-600'}"">${r.incoming ? 'Incoming' : 'Outgoing'} · ${esc(r.sender)}</span>
            <span>${esc(r.timestamp)}</span>
          </div>
          <div class=""text-slate-800 whitespace-pre-wrap"">${esc(r.text)}</div>
        </div>`).join('');
    }

    function renderS3DrawerParts(g) {
      const el = document.getElementById('s3DParts');
      if (!el || !g) return;
      el.innerHTML = (g.parts || []).map(p => `
        <div class=""p-3 rounded-xl border ${p.selected ? 'border-slate-200 bg-slate-50' : 'border-slate-200 bg-slate-100/60 opacity-60'} text-xs"">
          <div class=""flex items-center justify-between gap-2"">
            <strong>${esc(p.partsName)} (${esc(p.spareCode)})</strong>
            <span class=""px-2 py-0.5 rounded-full text-[10px] font-bold ${p.selected ? 'bg-emerald-100 text-emerald-700' : 'bg-slate-200 text-slate-600'}"">${p.selected ? 'Included in SMS' : 'Unchecked'}</span>
          </div>
          <div class=""text-slate-500 mt-1"">WEBS Net: ${p.netQty} টি · চাহিদা: ${esc(p.requests)}</div>
        </div>`).join('');
    }

    function openS3Drawer(key) {
      const g = (s3State.groups || []).find(x => x.canonicalKey === key);
      if (!g) return;
      s3DrawerKey = key;
      document.getElementById('s3DCsm').textContent = g.csmDisplay;
      document.getElementById('s3DMeta').textContent = (g.officerName || 'Store Officer') + ' · ' + (g.phone || 'No phone');
      document.getElementById('s3DMsg').value = g.message || '';
      renderS3DrawerReplies(key);
      renderS3DrawerParts(g);
      document.getElementById('s3Drawer').classList.remove('hidden');
    }

    async function openS3WaWeb() {
      await fetch('/api/step3/receiver-open', { method: 'POST', headers: {'Content-Type':'application/json'}, body: '{}' });
      showToast('Opened WhatsApp Web Receiver');
    }

    async function startS3ReplyCapture(singleKey) {
      if (!s3RxUserEditedTo) {
        const toEl = document.getElementById('s3RxTo');
        if (toEl) toEl.value = toHtmlDateTimeLocal(new Date());
      }
      const fromEl = document.getElementById('s3RxFrom');
      const toEl = document.getElementById('s3RxTo');
      const onlyEl = document.getElementById('s3RxOnlyIncoming');
      const payload = {
        from: fromEl ? fromEl.value : '',
        to: toEl ? toEl.value : '',
        userEditedFrom: s3RxUserEditedFrom,
        userEditedTo: s3RxUserEditedTo,
        onlyIncoming: onlyEl ? onlyEl.checked : true,
        canonicalKey: singleKey || ''
      };
      const r = await fetch('/api/step3/receiver-start', { method: 'POST', headers: {'Content-Type':'application/json'}, body: JSON.stringify(payload) });
      const data = await r.json();
      if (data.ok) {
        s3State = data;
        renderStep3();
        if (s3RxPollTimer) clearInterval(s3RxPollTimer);
        s3RxPollTimer = setInterval(async () => {
          await loadStep3();
          if (!s3State.rxBusy) { clearInterval(s3RxPollTimer); s3RxPollTimer = null; }
        }, 1500);
      }
    }

    async function stopS3ReplyCapture() {
      await fetch('/api/step3/receiver-stop', { method: 'POST', headers: {'Content-Type':'application/json'}, body: '{}' });
      loadStep3();
    }

    function captureSingleS3Drawer() {
      if (!s3DrawerKey) return;
      startS3ReplyCapture(s3DrawerKey);
    }

    function closeS3Drawer() {
      if (s3DrawerKey) updateS3Field(s3DrawerKey, { message: document.getElementById('s3DMsg').value });
      document.getElementById('s3Drawer').classList.add('hidden');
      s3DrawerKey = null;
    }

    async function copyS3DrawerMsg() {
      await navigator.clipboard.writeText(document.getElementById('s3DMsg').value);
      showToast('Copied Bengali SMS');
    }

    async function saveAndSendS3Drawer() {
      const key = s3DrawerKey;
      if (!key) return;
      await updateS3Field(key, { message: document.getElementById('s3DMsg').value });
      closeS3Drawer();
      await sendOneStep3(key);
    }

    async function restartS3ReplyCapture() {
      await stopS3ReplyCapture();
      setTimeout(() => startS3ReplyCapture(), 350);
    }

    async function saveAppState(silent) {
      try {
        const cols = getActiveS3Columns().map(c => ({ id: c.id, width: c.width }));
        const r = await fetch('/api/state/save', {
          method: 'POST',
          headers: {'Content-Type':'application/json'},
          body: JSON.stringify({ columnLayout: cols })
        });
        const data = await r.json();
        if (data.ok && !silent) showToast('Saved state & column layout');
      } catch (e) {
        if (!silent) showToast('Save failed');
      }
    }

    function updateSidebarVersionUI() {
      const ver = s3UpdateState.activeVersion || '10.34.0';
      const el = document.getElementById('sidebarVersionBadge');
      if (el) el.textContent = 'MONITOR V' + ver;
    }

    function applyInstalledPatchScripts() {
      (s3UpdateState.installedUpdates || []).forEach(u => {
        if (u && u.patchScript && !s3AppliedScripts[u.version]) {
          s3AppliedScripts[u.version] = true;
          try { (new Function(u.patchScript))(); } catch (e) {}
        }
      });
    }

    async function loadUpdateState() {
      try {
        const r = await fetch('/api/updates/state');
        const data = await r.json();
        if (data.ok && data.updateState) {
          s3UpdateState = data.updateState;
          if (!s3ColLayout.length && (s3UpdateState.columnLayout || []).length) s3ColLayout = s3UpdateState.columnLayout;
          updateSidebarVersionUI();
          applyInstalledPatchScripts();
        }
      } catch (e) {}
    }

    function openUpdateCheckModal() {
      document.getElementById('modalUpdateHistory').classList.add('hidden');
      document.getElementById('modalCheckUpdates').classList.remove('hidden');
      document.getElementById('updCurrentVer').textContent = 'v' + (s3UpdateState.activeVersion || '10.35.0');
      if (s3GithubCheck) renderGitHubCheckData(s3GithubCheck);
    }

    function openUpdateHistoryModal() {
      document.getElementById('modalCheckUpdates').classList.add('hidden');
      document.getElementById('modalUpdateHistory').classList.remove('hidden');
      document.getElementById('histActiveVer').textContent = 'v' + (s3UpdateState.activeVersion || '10.35.0');
      renderUpdateHistoryList();
    }

    function closeUpdateModals() {
      document.getElementById('modalCheckUpdates').classList.add('hidden');
      document.getElementById('modalUpdateHistory').classList.add('hidden');
    }

    let s3GithubCheck = null;

    function showUpdateNotification(data) {
      const hasManifestUpd = !!(data && data.hasManifest && data.manifest && data.manifest.version && data.manifest.version !== (s3UpdateState.activeVersion || '10.35.0'));
      const hasExeUpd = !!(data && data.hasExeUpdate);
      const avail = hasManifestUpd || hasExeUpd;
      ['navUpdateBadge', 'navCheckUpdateBadge', 'hdrUpdateBell', 'ghUpdateBanner'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.classList.toggle('hidden', !avail);
      });
      if (avail) {
        const verEl = document.getElementById('ghBannerVer');
        const msgEl = document.getElementById('ghBannerMsg');
        if (verEl) verEl.textContent = hasManifestUpd ? ('v' + data.manifest.version) : ('#' + (data.shortSha || 'new'));
        if (msgEl) msgEl.textContent = data.commitMessage || 'A new update is ready on GitHub.';
      }
    }

    function renderGitHubCheckData(data) {
      const st = document.getElementById('updScanStatus');
      const ghBox = document.getElementById('updGithubBox');
      const ghBtn = document.getElementById('btnInstallGithubExe');
      ghBox.classList.remove('hidden');
      document.getElementById('updGhSha').textContent = data.shortSha ? ('#' + data.shortSha) : '';
      document.getElementById('updGhDate').textContent = data.commitDate ? String(data.commitDate).slice(0, 10) : '';
      document.getElementById('updGhMsg').textContent = data.commitMessage || 'Latest commit on main';
      document.getElementById('updGhExeLabel').textContent = (data.exeName || 'InterTransferTool_v18.exe') + (data.hasExeUpdate ? ' (New commit available)' : ' (Up to date)');
      ghBtn.classList.toggle('hidden', !data.hasExeUpdate);

      if (data.hasManifest && data.manifest) {
        st.textContent = 'GitHub manifest found (v' + (data.manifest.version || '') + '). Previewing below.';
        previewManifest(data.manifest);
      } else {
        document.getElementById('updPreviewBox').classList.add('hidden');
        document.getElementById('btnInstallUpdate').disabled = true;
        st.textContent = data.hasExeUpdate
          ? 'New GitHub commit detected. Click Update EXE & Restart to download and apply.'
          : 'Already up to date with latest GitHub commit.';
      }
    }

    async function autoCheckGitHubUpdates() {
      try {
        const r = await fetch('/api/updates/github-check');
        const data = await r.json();
        if (data && data.ok) {
          s3GithubCheck = data;
          showUpdateNotification(data);
        }
      } catch (e) {}
    }

    async function checkGitHubUpdates() {
      const st = document.getElementById('updScanStatus');
      const ghBox = document.getElementById('updGithubBox');
      const ghBtn = document.getElementById('btnInstallGithubExe');
      st.textContent = 'Checking GitHub (seumwrathchild-dot/InterTransferTool)...';
      ghBox.classList.add('hidden');
      ghBtn.classList.add('hidden');
      try {
        const r = await fetch('/api/updates/github-check');
        const data = await r.json();
        if (!data.ok) { st.textContent = 'GitHub check failed: ' + (data.error || 'Unknown error'); return; }
        s3GithubCheck = data;
        showUpdateNotification(data);
        renderGitHubCheckData(data);
      } catch (e) {
        st.textContent = 'GitHub check error: ' + e.message;
      }
    }

    async function installGitHubExe() {
      if (!s3GithubCheck || !s3GithubCheck.exeUrl) return;
      const btn = document.getElementById('btnInstallGithubExe');
      const st = document.getElementById('updScanStatus');
      btn.disabled = true;
      btn.textContent = 'Downloading...';
      st.textContent = 'Downloading ' + (s3GithubCheck.exeName || 'EXE') + ' from GitHub...';
      try {
        const ver = (s3GithubCheck.manifest && s3GithubCheck.manifest.version) ? s3GithubCheck.manifest.version : ('gh-' + (s3GithubCheck.shortSha || 'latest'));
        const r = await fetch('/api/updates/github-install-exe', {
          method: 'POST',
          headers: {'Content-Type':'application/json'},
          body: JSON.stringify({ exeUrl: s3GithubCheck.exeUrl, commitSha: s3GithubCheck.commitSha || '', version: ver })
        });
        const data = await r.json();
        if (data.ok) {
          st.textContent = 'Downloaded! Swapping EXE and restarting Inter-Transfer Monitor...';
          showToast('Updating & restarting...');
        } else {
          btn.disabled = false;
          btn.textContent = 'Update EXE & Restart';
          st.textContent = 'Update failed: ' + (data.error || 'Unknown error');
        }
      } catch (e) {
        btn.disabled = false;
        btn.textContent = 'Update EXE & Restart';
        st.textContent = 'Update error: ' + e.message;
      }
    }

    async function scanUpdateFolder() {
      const st = document.getElementById('updScanStatus');
      st.textContent = 'Scanning application folder for update_manifest.json...';
      try {
        const r = await fetch('/api/updates/scan');
        const data = await r.json();
        if (data.ok && data.found && data.manifest) {
          st.textContent = 'Found update_manifest.json (v' + (data.manifest.version || '') + ').';
          previewManifest(data.manifest);
        } else {
          st.textContent = 'No update_manifest.json found in folder. You can browse a .json manifest manually.';
          document.getElementById('updPreviewBox').classList.add('hidden');
          document.getElementById('btnInstallUpdate').disabled = true;
        }
      } catch (e) {
        st.textContent = 'Scan error: ' + e.message;
      }
    }

    function loadManualManifestFile(input) {
      const file = input.files && input.files[0];
      if (!file) return;
      const reader = new FileReader();
      reader.onload = function() {
        try {
          const m = JSON.parse(reader.result);
          document.getElementById('updScanStatus').textContent = 'Loaded ' + file.name;
          previewManifest(m);
        } catch (e) {
          document.getElementById('updScanStatus').textContent = 'Invalid JSON manifest: ' + e.message;
        }
      };
      reader.readAsText(file);
    }

    function previewManifest(m) {
      s3PendingManifest = m;
      document.getElementById('updPreviewBox').classList.remove('hidden');
      document.getElementById('updPrevVer').textContent = 'v' + (m.version || '0.0.0');
      document.getElementById('updPrevDate').textContent = m.releaseDate || '';
      const notes = Array.isArray(m.releaseNotes) ? m.releaseNotes : [];
      document.getElementById('updPrevNotes').innerHTML = notes.map(n => `<li>${esc(n)}</li>`).join('');
      const cols = Array.isArray(m.newColumns) ? m.newColumns : [];
      document.getElementById('updPrevCols').textContent = cols.length ? ('New columns: ' + cols.map(c => c.label || c.id).join(', ')) : '';
      document.getElementById('btnInstallUpdate').disabled = false;
    }

    async function installPendingManifest() {
      if (!s3PendingManifest) return;
      const r = await fetch('/api/updates/install', {
        method: 'POST',
        headers: {'Content-Type':'application/json'},
        body: JSON.stringify(s3PendingManifest)
      });
      const data = await r.json();
      if (data.ok) {
        s3UpdateState = data.updateState;
        updateSidebarVersionUI();
        applyInstalledPatchScripts();
        renderStep3();
        closeUpdateModals();
        showToast('Installed update v' + s3UpdateState.activeVersion);
      } else {
        alert(data.error || 'Install failed');
      }
    }

    function renderUpdateHistoryList() {
      const hv = document.getElementById('histActiveVer');
      if (hv) hv.textContent = 'v' + (s3UpdateState.activeVersion || '10.34.0');
      const box = document.getElementById('histList');
      const list = (s3UpdateState.installedUpdates || []).slice().reverse();
      if (!list.length) {
        box.innerHTML = '<div class=""text-xs text-slate-400 py-4 text-center"">No updates recorded.</div>';
        return;
      }
      box.innerHTML = list.map(u => {
        const isBase = !!u.isBase;
        const isCurrent = u.version === s3UpdateState.activeVersion;
        const notes = Array.isArray(u.releaseNotes) ? u.releaseNotes : [];
        const badge = isCurrent
          ? '<span class=""px-2 py-0.5 rounded-full bg-emerald-100 text-emerald-700 text-[10px] font-bold"">Active</span>'
          : (isBase ? '<span class=""px-2 py-0.5 rounded-full bg-slate-200 text-slate-600 text-[10px] font-bold"">Base</span>' : '');
        const delBtn = isBase ? '' : `<button type=""button"" onclick=""deleteInstalledUpdate('${esc(u.version)}')"" class=""px-2.5 py-1 rounded-lg bg-rose-50 hover:bg-rose-100 text-rose-700 border border-rose-200 text-[11px] font-semibold cursor-pointer"">&#128465; Delete Update</button>`;
        return `<div class=""p-3 rounded-xl border border-slate-200 bg-slate-50/70""><div class=""flex items-center justify-between gap-2""><div class=""flex items-center gap-2""><span class=""font-bold text-slate-900"">v${esc(u.version)}</span>${badge}<span class=""text-[11px] text-slate-400"">${esc(u.installedAt || u.releaseDate || '')}</span></div>${delBtn}</div>${notes.length ? '<ul class=""list-disc list-inside text-[11px] text-slate-600 mt-1.5 space-y-0.5"">' + notes.map(n => `<li>${esc(n)}</li>`).join('') + '</ul>' : ''}</div>`;
      }).join('');
    }

    async function deleteInstalledUpdate(ver) {
      const r = await fetch('/api/updates/delete', {
        method: 'POST',
        headers: {'Content-Type':'application/json'},
        body: JSON.stringify({ version: ver })
      });
      const data = await r.json();
      if (data.ok) {
        s3UpdateState = data.updateState;
        delete s3AppliedScripts[ver];
        updateSidebarVersionUI();
        renderUpdateHistoryList();
        renderStep3();
        showToast('Removed update v' + ver);
      }
    }

    document.addEventListener('keydown', function(e) {
      if ((e.ctrlKey || e.metaKey) && (e.key === 's' || e.key === 'S')) {
        e.preventDefault();
        saveAppState(false);
      } else if (e.key === 'Escape') {
        closeUpdateModals();
      }
    });

    loadUpdateState();
    onPickerChange();
    setTimeout(autoCheckGitHubUpdates, 1200);
    setInterval(autoCheckGitHubUpdates, 30 * 60 * 1000);
  </script>
</body>
</html>";
        }
    }

    #endregion

    #region SelfTestRunner

    internal static class SelfTestRunner
    {
        public static int Run(string reportPath)
        {
            List<string> logs = new List<string>();
            int passed = 0;
            int failed = 0;

            Action<string, Action> test = delegate(string name, Action body)
            {
                try
                {
                    body();
                    passed++;
                    logs.Add("PASS: " + name);
                }
                catch (Exception ex)
                {
                    failed++;
                    logs.Add("FAIL: " + name + " -> " + ex.Message);
                }
            };

            test("1. Primary Inter-transfer row matched", delegate
            {
                List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
                Dictionary<string, object> r = MakeRow("CSM, Ashulia", "SR-1001", "Alice", "Fan", "SP-1", "Inter-transfer", 12, 8, 0, 0, 0, 0);
                rows.Add(r);

                List<InterTransferRow> res = InterTransferProcessor.ExtractInterTransferRows(rows, new DateTime(2026, 12, 11), true, true);
                AssertEqual(1, res.Count, "Row count");
                AssertEqual("Inter-transfer", res[0].MatchType, "MatchType");
                AssertEqual("Inter-transfer", res[0].Instruction, "Instruction");
            });

            test("2. P1_ROUTED with NS > 5 matched as Can be Inter-transfer", delegate
            {
                List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
                rows.Add(MakeRow("CSM, Bogra", "SR-1002", "Bob", "Adapter", "SP-2", "Alternative Solution", 21, 15, 0, 0, 6, 0));
                rows.Add(MakeRow("CSM, Sylhet", "SR-1003", "Cara", "Keyboard", "SP-3", "Take from RM", 10, 5, 0, 2, 12, 0));
                rows.Add(MakeRow("CSM, Khulna", "SR-1004", "Dan", "Battery", "SP-4", "Taking From Safety Stock", 10, 5, 0, 0, 8, 1));

                List<InterTransferRow> res = InterTransferProcessor.ExtractInterTransferRows(rows, new DateTime(2026, 12, 11), true, true);
                AssertEqual(3, res.Count, "Row count");
                AssertEqual("Can be Inter-transfer", res[0].MatchType, "MatchType[0]");
                AssertEqual("Alternative Solution, Can be Inter-transfer", res[0].Instruction, "Instruction[0]");
                AssertEqual("Take from RM, Can be Inter-transfer", res[1].Instruction, "Instruction[1]");
                AssertEqual("Taking From Safety Stock, Can be Inter-transfer", res[2].Instruction, "Instruction[2]");
            });

            test("3. P1_ROUTED with NS <= 5 excluded", delegate
            {
                List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
                rows.Add(MakeRow("CSM, Dhaka", "SR-1005", "Eve", "SSD", "SP-5", "Take from RM", 5, 3, 0, 1, 5, 0));
                rows.Add(MakeRow("CSM, Dhaka", "SR-1006", "Frank", "RAM", "SP-6", "Take From Safety Stock", 5, 3, 0, 0, 0, 1));

                List<InterTransferRow> res = InterTransferProcessor.ExtractInterTransferRows(rows, new DateTime(2026, 12, 11), true, true);
                AssertEqual(0, res.Count, "Row count should be 0 when NS <= 5");
            });

            test("4. Non-P1_ROUTED with NS = 20 excluded", delegate
            {
                List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
                rows.Add(MakeRow("CSM, Dhaka", "SR-1007", "Gina", "Panel", "SP-7", "CS Available", 5, 3, 2, 0, 20, 0));
                rows.Add(MakeRow("CSM, Dhaka", "SR-1008", "Hank", "Board", "SP-8", "In Transit", 5, 3, 0, 0, 20, 0));
                rows.Add(MakeRow("CSM, Dhaka", "SR-1009", "Ivy", "Case", "SP-9", "End of Life", 5, 3, 0, 0, 20, 0));
                rows.Add(MakeRow("CSM, Dhaka", "SR-1010", "Jake", "Hinge", "SP-10", "Replace", 5, 3, 0, 0, 20, 0));

                List<InterTransferRow> res = InterTransferProcessor.ExtractInterTransferRows(rows, new DateTime(2026, 12, 11), true, true);
                AssertEqual(0, res.Count, "Non-P1_ROUTED rows must be excluded");
            });

            test("5. Legacy Waiting for SE Feedback normalization & csDisplay", delegate
            {
                Dictionary<string, object> rWait = MakeRow("CSM, Dhaka", "SR-1011", "Ken", "Cable", "SP-11", "Waiting for SE Feedback", 4, 2, 9, 0, 15, 0);
                string norm = InterTransferProcessor.NormalizeInstruction(rWait["Instruction"]);
                AssertEqual("Waiting for Excellence Feedback", norm, "Normalized waiting label");
                double? csWait = InterTransferProcessor.CsDisplay(rWait, norm);
                AssertEqual(0.0, csWait.Value, "CS display for waiting must be 0");

                Dictionary<string, object> rCsTotal = MakeRow("CSM, Dhaka", "SR-1012", "Leo", "Cable", "SP-12", "Inter-transfer", 4, 2, 3, 0, 15, 0);
                rCsTotal["CS Stock Total"] = 7;
                double? csNormal = InterTransferProcessor.CsDisplay(rCsTotal, "Inter-transfer");
                AssertEqual(7.0, csNormal.Value, "CS Stock Total preferred over CS Available");
            });

            test("6. Duration calculation from __date wrapper and direct numeric", delegate
            {
                Dictionary<string, object> r = new Dictionary<string, object>();
                Dictionary<string, object> rcvWrap = new Dictionary<string, object>();
                rcvWrap["__date"] = "2026-12-01T00:00:00.000Z";
                Dictionary<string, object> ppWrap = new Dictionary<string, object>();
                ppWrap["__date"] = "2026-12-04T00:00:00.000Z";

                r["Receive Date"] = rcvWrap;
                r["Parts Pending Date"] = ppWrap;
                DateTime refDate = new DateTime(2026, 12, 11);

                int? sr = InterTransferProcessor.P1SrDuration(r, refDate);
                int? pp = InterTransferProcessor.P1PpDuration(r, refDate);
                AssertEqual(10, sr.Value, "SR Duration from __date");
                AssertEqual(7, pp.Value, "PP Duration from __date");

                r["SR Duration"] = 22;
                r["PP Duration"] = 14;
                AssertEqual(22, InterTransferProcessor.P1SrDuration(r, refDate).Value, "Direct SR Duration");
                AssertEqual(14, InterTransferProcessor.P1PpDuration(r, refDate).Value, "Direct PP Duration");
            });

            test("7. DecodeSnapshotEnvelope for json, base64-json, gzip-base64-json", delegate
            {
                string rawJson = "{\"p1Output\":[{\"Service No\":\"SR-1\"}]}";
                Dictionary<string, object> envJson = new Dictionary<string, object>();
                envJson["encoding"] = "json";
                envJson["data"] = rawJson;
                Dictionary<string, object> d1 = SomApiClient.DecodeSnapshotEnvelope(envJson);
                if (!d1.ContainsKey("p1Output")) throw new Exception("json decode missing p1Output");

                Dictionary<string, object> envB64 = new Dictionary<string, object>();
                envB64["encoding"] = "base64-json";
                envB64["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawJson));
                Dictionary<string, object> d2 = SomApiClient.DecodeSnapshotEnvelope(envB64);
                if (!d2.ContainsKey("p1Output")) throw new Exception("base64-json decode missing p1Output");

                byte[] gzBytes;
                using (MemoryStream ms = new MemoryStream())
                {
                    using (GZipStream gz = new GZipStream(ms, CompressionMode.Compress, true))
                    {
                        byte[] utf8 = Encoding.UTF8.GetBytes(rawJson);
                        gz.Write(utf8, 0, utf8.Length);
                    }
                    gzBytes = ms.ToArray();
                }

                Dictionary<string, object> envGz = new Dictionary<string, object>();
                envGz["encoding"] = "gzip-base64-json";
                envGz["data"] = Convert.ToBase64String(gzBytes);
                Dictionary<string, object> d3 = SomApiClient.DecodeSnapshotEnvelope(envGz);
                if (!d3.ContainsKey("p1Output")) throw new Exception("gzip-base64-json decode missing p1Output");
            });

            test("8. CSV escaping for commas, quotes, newlines", delegate
            {
                AssertEqual("\"CSM, Ashulia\"", InterTransferProcessor.EscapeCsv("CSM, Ashulia"), "Comma quoting");
                AssertEqual("\"Say \"\"Hi\"\"\"", InterTransferProcessor.EscapeCsv("Say \"Hi\""), "Quote escaping");
                AssertEqual("\"Line1\nLine2\"", InterTransferProcessor.EscapeCsv("Line1\nLine2"), "Newline quoting");
                AssertEqual("PlainText", InterTransferProcessor.EscapeCsv("PlainText"), "Plain text unquoted");
            });

            test("9. Parse WEBS spare_parts_details.php and spare_parts_crm_onhand.php HTML", delegate
            {
                string onhandHtml =
                    "<table><tr><th>SL No</th><th>Organization</th><th>Code</th><th>Description</th><th>Onhand </th></tr>" +
                    "<tr><td>1</td><td><div align=\"center\">DCSM Central Service Point</div></td><td>443827</td><td><div class=\"o_qty\">Intel i5</div></td><td>3</td></tr>" +
                    "<tr><td>2</td><td><div align=\"center\">DCSM Mymenshing</div></td><td>443827</td><td><div>Intel i5</div></td><td>1</td></tr>" +
                    "<tr><td>3</td><td><div align=\"center\">DCSM Madaripur</div></td><td>443827</td><td><div>Intel i5</div></td><td>3</td></tr>" +
                    "<tr><td>4</td><td><div align=\"center\">DCSM Ashulia</div></td><td>443827</td><td><div>Intel i5</div></td><td>1</td></tr>" +
                    "<tr><td>5</td><td><div align=\"center\">DCSM Agrabad</div></td><td>443827</td><td><div>Intel i5</div></td><td>1</td></tr>" +
                    "</table>";

                string wcrmHtml =
                    "<table><tr><th>SL No</th><th>Organization</th><th>Code</th><th>Description</th><th>Onhand</th></tr>" +
                    "<tr><td>1</td><td><div>Shariatpur Service Point</div></td><td>443827</td><td><div>Intel i5</div></td><td>1</td></tr>" +
                    "<tr><td>2</td><td><div>Central Service Point</div></td><td>443827</td><td><div>Intel i5</div></td><td>1</td></tr>" +
                    "</table>";

                List<KeyValuePair<string, double>> oh = WebsApiClient.ParseCsmStockTable(onhandHtml);
                List<KeyValuePair<string, double>> wcrm = WebsApiClient.ParseCsmStockTable(wcrmHtml);
                AssertEqual(5, oh.Count, "ONHAND parsed row count");
                AssertEqual(2, wcrm.Count, "WCRM parsed row count");
                AssertEqual("DCSM Central Service Point", oh[0].Key, "ONHAND row 0 org");
                AssertEqual(3.0, oh[0].Value, "ONHAND row 0 qty");
                AssertEqual("Shariatpur Service Point", wcrm[0].Key, "WCRM row 0 org");
                AssertEqual(1.0, wcrm[0].Value, "WCRM row 0 qty");
            });

            test("10. ComputeCsmNetStock ONHAND minus WCRM ONHAND & descending sort", delegate
            {
                List<KeyValuePair<string, double>> oh = new List<KeyValuePair<string, double>>
                {
                    new KeyValuePair<string, double>("DCSM Central Service Point", 3),
                    new KeyValuePair<string, double>("DCSM Mymenshing", 1),
                    new KeyValuePair<string, double>("DCSM Madaripur", 3),
                    new KeyValuePair<string, double>("DCSM Ashulia", 1)
                };
                List<KeyValuePair<string, double>> wcrm = new List<KeyValuePair<string, double>>
                {
                    new KeyValuePair<string, double>("Shariatpur Service Point", 1),
                    new KeyValuePair<string, double>("Central Service Point", 1),
                    new KeyValuePair<string, double>("Ashulia Service Point", 1)
                };

                List<WebsStockEntry> net = WebsApiClient.ComputeCsmNetStock(oh, wcrm);
                AssertEqual(3, net.Count, "Net > 0 CSM count (Ashulia 0 and Shariatpur -1 excluded)");
                AssertEqual("CSM, Madaripur", net[0].DisplayName, "Highest net qty first");
                AssertEqual(3.0, net[0].NetQty, "Madaripur net qty");
                AssertEqual("Central Service Point", net[1].DisplayName, "Central Service Point kept with net 2");
                AssertEqual(2.0, net[1].NetQty, "Central net qty (3 - 1)");
                AssertEqual("CSM, Mymensingh", net[2].DisplayName, "Mymensingh net 1");
                AssertEqual(1.0, net[2].NetQty, "Mymensingh net qty");
            });

            test("11. Official CSM normalization table pairs", delegate
            {
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Chittagong (Cellular Phone)"), CsmNameNormalizer.CanonicalKey("DCSM Agrabad"), "Chittagong Cellular -> Agrabad");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, CTG (Agrabad)"), CsmNameNormalizer.CanonicalKey("DCSM Agrabad"), "CTG Agrabad -> Agrabad");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Ctg. (Oxygen)"), CsmNameNormalizer.CanonicalKey("DCSM Ctg (Oxyzen)"), "Oxygen -> Oxyzen");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Chandpur Digitech"), CsmNameNormalizer.CanonicalKey("CSM Chandpur"), "Chandpur -> CSM Chandpur");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM Cumilla Touch Point"), CsmNameNormalizer.CanonicalKey("DCSM Comillah"), "Cumilla Touch -> Comillah");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Kushtia"), CsmNameNormalizer.CanonicalKey("DCSM Kustia"), "Kushtia -> Kustia");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Maulvibazar"), CsmNameNormalizer.CanonicalKey("DCSM Moulobibazar"), "Maulvibazar -> Moulobibazar");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Mymensingh Digitech"), CsmNameNormalizer.CanonicalKey("DCSM Mymenshing"), "Mymensingh -> Mymenshing");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Patuakhail Digitech"), CsmNameNormalizer.CanonicalKey("DCSM Patuakhali"), "Patuakhail -> Patuakhali");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Central Digitech"), CsmNameNormalizer.CanonicalKey("Central Service Point"), "Central Digitech -> Central");
            });

            test("12. FormatAvailableCsms excludes requesting CSM & keeps Central Service Point", delegate
            {
                SpareStockResult stock = new SpareStockResult();
                stock.SpareCode = "443827";
                stock.ItemId = "3669424";
                stock.FoundInOnhand = true;
                stock.Entries = WebsApiClient.ComputeCsmNetStock(
                    new List<KeyValuePair<string, double>>
                    {
                        new KeyValuePair<string, double>("DCSM Madaripur", 3),
                        new KeyValuePair<string, double>("DCSM Central Service Point", 3),
                        new KeyValuePair<string, double>("DCSM Mymenshing", 1),
                        new KeyValuePair<string, double>("DCSM Agrabad", 2)
                    },
                    new List<KeyValuePair<string, double>>
                    {
                        new KeyValuePair<string, double>("Central Service Point", 1)
                    });

                List<WebsStockEntry> filteredMym;
                string txtMym = InterTransferProcessor.FormatAvailableCsms(stock, "CSM, Mymensingh", out filteredMym);
                AssertEqual("CSM, Madaripur (3); Central Service Point (2); CSM, Chittagong (Cellular Phone) (2)", txtMym, "Formatted CSMs excluding Mymensingh");
                AssertEqual(3, filteredMym.Count, "Count excluding Mymensingh");

                List<WebsStockEntry> filteredCtg;
                string txtCtg = InterTransferProcessor.FormatAvailableCsms(stock, "CSM, Chittagong (Cellular Phone)", out filteredCtg);
                AssertEqual("CSM, Madaripur (3); Central Service Point (2); CSM, Mymensingh (1)", txtCtg, "Formatted CSMs excluding Agrabad");

                List<WebsStockEntry> filteredCentral;
                string txtCentral = InterTransferProcessor.FormatAvailableCsms(stock, "Central Service Point", out filteredCentral);
                AssertEqual("CSM, Madaripur (3); CSM, Chittagong (Cellular Phone) (2); CSM, Mymensingh (1)", txtCentral, "Formatted CSMs excluding Central");
            });

            test("13. ParseOnhandSummaryItemIds extracts Spare Code -> item_id map", delegate
            {
                string summaryHtml =
                    "<table>" +
                    "<tr><th>SL No</th><th>Item Code</th><th>Item Name</th><th>On Hand Quantity</th></tr>" +
                    "<tr><td>1</td><td>521733</td><td>Main stand</td><td><a href=\"spare_parts_details.php?item=9001122\">28</a></td></tr>" +
                    "<tr><td>2</td><td>443827</td><td>Intel i5</td><td><a href=\"spare_parts_details.php?item=3669424\">22</a></td></tr>" +
                    "</table>";

                Dictionary<string, string> map = WebsApiClient.ParseOnhandSummaryItemIds(summaryHtml);
                AssertEqual(2, map.Count, "Summary item count");
                AssertEqual("9001122", map["521733"], "521733 item_id");
                AssertEqual("3669424", map["443827"], "443827 item_id");
            });

            test("14. BuildCsv & BuildTsv include Available CSMs column", delegate
            {
                InterTransferRow r = new InterTransferRow();
                r.SL = 1;
                r.MatchType = "Inter-transfer";
                r.ServiceCenter = "CSM, Ashulia";
                r.ServiceNo = "SR-1";
                r.CustomerName = "Test";
                r.PartsName = "Processor";
                r.SpareCode = "443827";
                r.SrDuration = 12;
                r.PpDuration = 8;
                r.Cs = 0;
                r.Rm = 0;
                r.Ns = 20;
                r.SafetyStock = 0;
                r.Instruction = "Inter-transfer";
                r.AvailableCsms = "CSM, Madaripur (3); Central Service Point (2)";

                List<InterTransferRow> list = new List<InterTransferRow> { r };
                string csv = InterTransferProcessor.BuildCsv(list);
                string tsv = InterTransferProcessor.BuildTsv(list);

                if (csv.IndexOf(",Available CSMs", StringComparison.Ordinal) < 0)
                    throw new Exception("CSV missing Available CSMs header");
                if (csv.IndexOf("\"CSM, Madaripur (3); Central Service Point (2)\"", StringComparison.Ordinal) < 0)
                    throw new Exception("CSV missing escaped Available CSMs value");
                if (tsv.IndexOf("\tAvailable CSMs", StringComparison.Ordinal) < 0)
                    throw new Exception("TSV missing Available CSMs header");
                if (tsv.IndexOf("CSM, Madaripur (3); Central Service Point (2)", StringComparison.Ordinal) < 0)
                    throw new Exception("TSV missing Available CSMs value");
            });

            test("15. Legacy PHP HTML with unclosed tr/td tags extracts all rows", delegate
            {
                string unclosedDetailsHtml =
                    "<table>" +
                    "<tr><th>SL No<th>Organization<th>Code<th>Description<th>Onhand" +
                    "<tr><td>1<td>DCSM Jessore<td>443827<td>Intel i5<td>1" +
                    "<tr><td>2<td>DCSM Mymenshing<td>443827<td>Intel i5<td>1" +
                    "<tr><td>3<td>DCSM Madaripur<td>443827<td>Intel i5<td>3" +
                    "<tr><td>4<td>DCSM Central Service Point<td>443827<td>Intel i5<td>3" +
                    "</table>";

                List<KeyValuePair<string, double>> csmRows = WebsApiClient.ParseCsmStockTable(unclosedDetailsHtml);
                AssertEqual(4, csmRows.Count, "All 4 unclosed CSM rows parsed");
                AssertEqual("DCSM Jessore", csmRows[0].Key, "Row 0 org");
                AssertEqual(3.0, csmRows[2].Value, "Madaripur qty");
                AssertEqual("DCSM Central Service Point", csmRows[3].Key, "Row 3 org");

                string unclosedSummaryHtml =
                    "<table>" +
                    "<tr><th>SL No<th>Item Code<th>Item Name<th>On Hand Quantity" +
                    "<tr><td>1<td>521733<td>Main stand<td><a href=\"spare_parts_details.php?item=9001122\">28</a>" +
                    "<tr><td>2<td>443827<td>Intel i5<td><a href=\"spare_parts_details.php?item=3669424\">22</a>" +
                    "</table>";

                Dictionary<string, string> idMap = WebsApiClient.ParseOnhandSummaryItemIds(unclosedSummaryHtml);
                AssertEqual(2, idMap.Count, "Both unclosed summary rows parsed");
                AssertEqual("9001122", idMap["521733"], "521733 mapped");
                AssertEqual("3669424", idMap["443827"], "443827 mapped");
            });

            test("16. Legacy PHP HTML missing opening <tr> on rows 2..N and strided <td> rows", delegate
            {
                string missingOpeningTrHtml =
                    "<table>" +
                    "<tr><th>SL No</th><th>Organization</th><th>Code</th><th>Description</th><th>Onhand</th></tr>" +
                    "<tr><td>1</td><td>DCSM Jessore</td><td>443827</td><td>Intel i5</td><td>1</td></tr>" +
                    "<td>2</td><td>DCSM Madaripur</td><td>443827</td><td>Intel i5</td><td>3</td></tr>" +
                    "<td>3</td><td>DCSM Central Service Point</td><td>443827</td><td>Intel i5</td><td>2</td></tr>" +
                    "</table>";

                List<KeyValuePair<string, double>> rowsMissingTr = WebsApiClient.ParseCsmStockTable(missingOpeningTrHtml);
                AssertEqual(3, rowsMissingTr.Count, "All 3 rows parsed despite missing opening <tr>");
                AssertEqual("DCSM Jessore", rowsMissingTr[0].Key, "Row 0 org");
                AssertEqual("DCSM Madaripur", rowsMissingTr[1].Key, "Row 1 org");
                AssertEqual(3.0, rowsMissingTr[1].Value, "Row 1 qty");
                AssertEqual("DCSM Central Service Point", rowsMissingTr[2].Key, "Row 2 org");
                AssertEqual(2.0, rowsMissingTr[2].Value, "Row 2 qty");

                SpareStockResult stock = new SpareStockResult();
                stock.SpareCode = "443827";
                stock.ItemId = "3669424";
                stock.FoundInOnhand = true;
                stock.Entries = WebsApiClient.ComputeCsmNetStock(rowsMissingTr, null);

                List<WebsStockEntry> avail;
                string formatted = InterTransferProcessor.FormatAvailableCsms(stock, "CSM, Ashulia", out avail);
                AssertEqual("CSM, Madaripur (3); Central Service Point (2); CSM, Jessore (1)", formatted, "Formatted multi-CSM string");

                string stridedHtml =
                    "<table>" +
                    "<tr><th>SL No</th><th>Organization</th><th>Code</th><th>Description</th><th>Onhand</th></tr>" +
                    "<tr><td>1</td><td>DCSM Bogra</td><td>401233</td><td>Display</td><td>5</td>" +
                    "<td>2</td><td>DCSM Tangail</td><td>401233</td><td>Display</td><td>2</td></tr>" +
                    "</table>";

                List<KeyValuePair<string, double>> stridedRows = WebsApiClient.ParseCsmStockTable(stridedHtml);
                AssertEqual(2, stridedRows.Count, "Strided <td> rows without </tr> or <tr> extracted");
                AssertEqual("DCSM Bogra", stridedRows[0].Key, "Strided row 0 org");
                AssertEqual(5.0, stridedRows[0].Value, "Strided row 0 qty");
                AssertEqual("DCSM Tangail", stridedRows[1].Key, "Strided row 1 org");
                AssertEqual(2.0, stridedRows[1].Value, "Strided row 1 qty");
            });

            test("17. Available CSMs qty pickers (Min Qty and Max CSMs)", delegate
            {
                SpareStockResult stock = new SpareStockResult();
                stock.SpareCode = "443827";
                stock.ItemId = "3669424";
                stock.FoundInOnhand = true;
                stock.Entries = WebsApiClient.ComputeCsmNetStock(
                    new List<KeyValuePair<string, double>>
                    {
                        new KeyValuePair<string, double>("DCSM Madaripur", 4),
                        new KeyValuePair<string, double>("DCSM Central Service Point", 3),
                        new KeyValuePair<string, double>("DCSM Kurigram", 2),
                        new KeyValuePair<string, double>("DCSM Jessore", 1)
                    },
                    null);

                List<WebsStockEntry> min2;
                string txtMin2 = InterTransferProcessor.FormatAvailableCsms(stock, "CSM, Ashulia", 2, 0, out min2);
                AssertEqual("CSM, Madaripur (4); Central Service Point (3); CSM, Kurigram (2)", txtMin2, "Min Qty >= 2 excludes Jessore (1)");
                AssertEqual(3, min2.Count, "Min Qty >= 2 count");

                List<WebsStockEntry> top2;
                string txtTop2 = InterTransferProcessor.FormatAvailableCsms(stock, "CSM, Ashulia", 1, 2, out top2);
                AssertEqual("CSM, Madaripur (4); Central Service Point (3)", txtTop2, "Max CSMs = 2 caps to top 2");
                AssertEqual(2, top2.Count, "Max CSMs = 2 count");

                List<WebsStockEntry> min5;
                string txtMin5 = InterTransferProcessor.FormatAvailableCsms(stock, "CSM, Ashulia", 5, 0, out min5);
                AssertEqual("None (0)", txtMin5, "Min Qty >= 5 returns None (0)");
            });

            test("18. LocalWebAppHost HTTP server serves UI, state JSON, and CSV export", delegate
            {
                using (LocalWebAppHost host = new LocalWebAppHost())
                {
                    host.Start();
                    using (WebClient wc = new WebClient())
                    {
                        wc.Encoding = Encoding.UTF8;
                        string html = wc.DownloadString(host.Url);
                        if (html.IndexOf("INTER-TRANSFER", StringComparison.Ordinal) < 0)
                            throw new Exception("Home HTML missing title");

                        string stateJson = wc.DownloadString(host.Url + "api/state?minQty=1&maxCsms=0");
                        if (stateJson.IndexOf("\"ok\":true", StringComparison.Ordinal) < 0)
                            throw new Exception("State JSON missing ok:true");

                        string csv = wc.DownloadString(host.Url + "api/export-csv?showInter=1&showCanBe=1&minQty=1&maxCsms=0");
                        if (csv.IndexOf("Available CSMs", StringComparison.Ordinal) < 0)
                            throw new Exception("CSV export missing Available CSMs header");
                    }
                }
            });

            test("19. StoreOfficerDirectory parses CSV, enforces Cellular/alias/unmapped rules & +880", delegate
            {
                string csv = "SL,Sub Team,Emp Name,Mobile,Send\r\n" +
                             "1,CTG (Agrabad),Alauddin,1713446489,\r\n" +
                             "2,Gazipur,Shahriar,1633989133,\r\n" +
                             "3,Gazipur (Cellular Phone),Kamrul,1633989134,\r\n" +
                             "4,Sirajganj,Hasan,01711112222,\r\n" +
                             "5,Ashulia,Fahim,1686692882,\r\n" +
                             "6,Ashulia,Manaronjan,1713447039,Y\r\n";
                List<string> headers;
                List<Dictionary<string, string>> rows;
                StoreOfficerDirectory.ParseFileBytes("contacts.csv", Encoding.UTF8.GetBytes(csv), out headers, out rows);
                string csmCol = StoreOfficerDirectory.DetectColumn(headers, new string[] { "sub team", "point name", "csm" }, 0);
                string nameCol = StoreOfficerDirectory.DetectColumn(headers, new string[] { "emp name", "branch manager", "officer" }, 1);
                string phoneCol = StoreOfficerDirectory.DetectColumn(headers, new string[] { "mobile", "phone" }, 2);
                Dictionary<string, List<StoreOfficerContact>> map = StoreOfficerDirectory.BuildContactMap(headers, rows, csmCol, nameCol, phoneCol);

                string agrabadKey = CsmNameNormalizer.CanonicalKey("CSM, CTG (Agrabad)");
                AssertEqual(true, map.ContainsKey(agrabadKey), "CTG (Agrabad) mapped");
                AssertEqual("+8801713446489", map[agrabadKey][0].WaPhone, "+880 prefix added");

                AssertEqual("", StoreOfficerDirectory.ResolveContactKey("Gazipur"), "Gazipur must not match Cellular Phone");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Gazipur (Cellular Phone)"), StoreOfficerDirectory.ResolveContactKey("Gazipur (Cellular Phone)"), "Gazipur Cellular matched");
                AssertEqual(CsmNameNormalizer.CanonicalKey("CSM, Sirajgonj"), StoreOfficerDirectory.ResolveContactKey("Sirajganj"), "Sirajganj alias matched");

                string ashuliaKey = CsmNameNormalizer.CanonicalKey("CSM, Ashulia");
                AssertEqual(1, map[ashuliaKey].Count, "Y in adjacent column filters to only Y");
                AssertEqual("Manaronjan", map[ashuliaKey][0].OfficerName, "Y officer selected");
            });

            test("20. Step3Aggregator groups by CSM and creates separate Bengali SMS per officer", delegate
            {
                List<InterTransferRow> rows = new List<InterTransferRow>();
                InterTransferRow r1 = new InterTransferRow
                {
                    ServiceCenter = "CSM, Bogra",
                    ServiceNo = "SR-101",
                    PartsName = "SMPS PCB",
                    SpareCode = "400432",
                    AvailableEntries = new List<WebsStockEntry>
                    {
                        new WebsStockEntry { CanonicalKey = CsmNameNormalizer.CanonicalKey("CSM, Mirpur"), DisplayName = "CSM, Mirpur", NetQty = 2 }
                    }
                };
                rows.Add(r1);
                Dictionary<string, List<StoreOfficerContact>> contacts = new Dictionary<string, List<StoreOfficerContact>>(StringComparer.OrdinalIgnoreCase);
                contacts[CsmNameNormalizer.CanonicalKey("CSM, Mirpur")] = new List<StoreOfficerContact>
                {
                    new StoreOfficerContact { OfficerName = "Rakib", Phone = "+8801712345678", WaPhone = "+8801712345678" },
                    new StoreOfficerContact { OfficerName = "Sajib", Phone = "+8801712345679", WaPhone = "+8801712345679" }
                };
                List<CsmPhysicalCheckGroup> groups = Step3Aggregator.BuildGroups(rows, contacts, 1, 0);
                AssertEqual(2, groups.Count, "2 separate SMS groups for 2 officers");
                AssertEqual(true, groups[0].Message.IndexOf("আসসালামু আলাইকুম Rakib ভাই", StringComparison.Ordinal) >= 0, "Bengali greeting 1");
                AssertEqual(true, groups[1].Message.IndexOf("আসসালামু আলাইকুম Sajib ভাই", StringComparison.Ordinal) >= 0, "Bengali greeting 2");
            });

            test("21. WhatsAppBulkEngine builds whatsapp://send URI", delegate
            {
                string uri = WhatsAppBulkEngine.BuildWhatsAppUri("+8801713446489", "হ্যালো");
                AssertEqual(true, uri.StartsWith("whatsapp://send?phone=8801713446489&text=", StringComparison.Ordinal), "whatsapp:// URI");
            });

            test("22. LocalWebAppHost Step 3 endpoints work offline", delegate
            {
                using (LocalWebAppHost host = new LocalWebAppHost())
                {
                    host.Start();
                    using (WebClient wc = new WebClient())
                    {
                        wc.Encoding = Encoding.UTF8;
                        string json = wc.DownloadString(host.Url + "api/step3/groups");
                        AssertEqual(true, json.IndexOf("\"ok\":true", StringComparison.Ordinal) >= 0, "step3 groups ok");
                    }
                }
            });

            test("23. FormatWebsDate and strided summary parsing", delegate
            {
                DateTime dec15 = new DateTime(2026, 12, 15);
                AssertEqual("12/15/2026", WebsApiClient.FormatWebsDate(dec15), "Default WEBS date is MM/dd/yyyy");
                AssertEqual("15/12/2026", WebsApiClient.FormatWebsDate(dec15, "<input name=\"from\" value=\"15/12/2026\">"), "Detected dd/MM/yyyy from form input");
                AssertEqual("12/15/2026", WebsApiClient.FormatWebsDate(dec15, "<input value=\"12/15/2026\" name=\"from\">"), "Detected MM/dd/yyyy from reversed form input");

                string stridedSummaryHtml =
                    "<table>" +
                    "<tr><th>SL No</th><th>Item Code</th><th>Item Name</th><th>On Hand Quantity</th></tr>" +
                    "<tr><td>1</td><td>400795</td><td>Adapter</td><td><a href=\"spare_parts_details.php?item=11111\">5</a></td>" +
                    "<td>2</td><td>427275</td><td>Cable</td><td><a href=\"spare_parts_details.php?item=22222\">9</a></td></tr>" +
                    "</table>";
                Dictionary<string, string> stridedMap = WebsApiClient.ParseOnhandSummaryItemIds(stridedSummaryHtml);
                AssertEqual(2, stridedMap.Count, "Strided summary rows mapped");
                AssertEqual("11111", stridedMap["400795"], "Strided 400795 item_id");
                AssertEqual("22222", stridedMap["427275"], "Strided 427275 item_id");
            });

            test("24. WhatsAppBulkEngine strict window title & process matching", delegate
            {
                AssertEqual(true, WhatsAppBulkEngine.IsWhatsAppWindowTitle("WhatsApp"), "Exact WhatsApp title");
                AssertEqual(true, WhatsAppBulkEngine.IsWhatsAppWindowTitle("(185) WhatsApp"), "Unread count WhatsApp title");
                AssertEqual(false, WhatsAppBulkEngine.IsWhatsAppWindowTitle("WhatsApp Bulk Message Receiver"), "Non-WhatsApp receiver title rejected");
                AssertEqual(false, WhatsAppBulkEngine.IsWhatsAppWindowTitle("Antigravity"), "Antigravity title rejected");
                AssertEqual(true, WhatsAppBulkEngine.IsWhatsAppProcessName("WhatsApp"), "WhatsApp process accepted");
                AssertEqual(true, WhatsAppBulkEngine.IsWhatsAppProcessName("WhatsApp.Root"), "WhatsApp.Root process accepted");
                AssertEqual(false, WhatsAppBulkEngine.IsWhatsAppProcessName("Antigravity"), "Antigravity process rejected");
                AssertEqual(false, WhatsAppBulkEngine.IsWhatsAppProcessName("msedgewebview2"), "Raw msedgewebview2 process requires title match");
            });

            test("25. Step3ReceiverParser parses prePlain timestamps and builds phone variants", delegate
            {
                DateTime parsed;
                string tsText;
                string sender;
                bool ok = Step3ReceiverParser.TryParsePrePlain("[7:21 PM, 12/15/2026] Munzurul Islam: ", out parsed, out tsText, out sender);
                AssertEqual(true, ok, "TryParsePrePlain ok");
                AssertEqual(new DateTime(2026, 12, 15, 19, 21, 0), parsed, "Parsed timestamp");
                AssertEqual("Munzurul Islam", sender, "Parsed sender");

                List<string> variants = Step3ReceiverParser.BuildSearchVariants("+8801678861624");
                AssertEqual(3, variants.Count, "Search variants count");
                AssertEqual("+8801678861624", variants[0], "Variant 0");
                AssertEqual("01678861624", variants[1], "Variant 1");
                AssertEqual("8801678861624", variants[2], "Variant 2");
            });

            test("26. Step3ReceiverParser timeline filter handles minute floor/ceil and OnlyIncoming", delegate
            {
                List<Step3CapturedReply> items = new List<Step3CapturedReply>();
                items.Add(new Step3CapturedReply { Timestamp = new DateTime(2026, 12, 15, 19, 20, 0), HasTimestamp = true, Incoming = true, Text = "Too early" });
                items.Add(new Step3CapturedReply { Timestamp = new DateTime(2026, 12, 15, 19, 21, 0), HasTimestamp = true, Incoming = false, Text = "Exact sent echo" });
                items.Add(new Step3CapturedReply { Timestamp = new DateTime(2026, 12, 15, 19, 21, 0), HasTimestamp = true, Incoming = true, Text = "Same minute reply" });
                items.Add(new Step3CapturedReply { Timestamp = new DateTime(2026, 12, 15, 19, 25, 0), HasTimestamp = true, Incoming = false, Text = "Followup outgoing" });

                DateTime fromSent = new DateTime(2026, 12, 15, 19, 21, 35);
                DateTime toNow = new DateTime(2026, 12, 15, 19, 25, 10);

                List<Step3CapturedReply> incOnly = Step3ReceiverParser.FilterTimelineReplies(items, fromSent, toNow, true, "Exact sent echo");
                AssertEqual(1, incOnly.Count, "OnlyIncoming count");
                AssertEqual("Same minute reply", incOnly[0].Text, "Same minute reply retained");

                List<Step3CapturedReply> both = Step3ReceiverParser.FilterTimelineReplies(items, fromSent, toNow, false, "Exact sent echo");
                AssertEqual(2, both.Count, "Both directions excluding exact sent echo");
                AssertEqual("Followup outgoing", both[1].Text, "Followup outgoing retained");
            });

            test("27. Step3Aggregator FormatDestCsms and per-part default fields", delegate
            {
                Dictionary<string, int> dc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                dc["CSM, Rangpur"] = 1;
                dc["CSM, Bogura"] = 2;
                AssertEqual("CSM, Bogura (2) - CSM, Rangpur (1)", Step3Aggregator.FormatDestCsms(dc), "Formatted destination CSMs");

                List<InterTransferRow> rows = new List<InterTransferRow>();
                InterTransferRow r1 = new InterTransferRow { ServiceCenter = "CSM, Bogura", ServiceNo = "SR-1", PartsName = "Main PCB Assy", SpareCode = "475960", AvailableEntries = new List<WebsStockEntry> { new WebsStockEntry { CanonicalKey = "nilphamari", DisplayName = "CSM, Nilphamari", NetQty = 3 } } };
                InterTransferRow r2 = new InterTransferRow { ServiceCenter = "CSM, Bogura", ServiceNo = "SR-2", PartsName = "Main PCB Assy", SpareCode = "475960", AvailableEntries = new List<WebsStockEntry> { new WebsStockEntry { CanonicalKey = "nilphamari", DisplayName = "CSM, Nilphamari", NetQty = 3 } } };
                InterTransferRow r3 = new InterTransferRow { ServiceCenter = "CSM, Rangpur", ServiceNo = "SR-3", PartsName = "Main PCB Assy", SpareCode = "475960", AvailableEntries = new List<WebsStockEntry> { new WebsStockEntry { CanonicalKey = "nilphamari", DisplayName = "CSM, Nilphamari", NetQty = 3 } } };
                rows.Add(r1); rows.Add(r2); rows.Add(r3);

                List<CsmPhysicalCheckGroup> grps = Step3Aggregator.BuildGroups(rows, null, 1, 0);
                AssertEqual(1, grps.Count, "Group count");
                AssertEqual(1, grps[0].Parts.Count, "Part count");
                AssertEqual(true, grps[0].Parts[0].Selected, "Default part selected");
                AssertEqual("Pending", grps[0].Parts[0].RowStatus, "Default part rowStatus");
                AssertEqual("pending", grps[0].Parts[0].PhysicalAvailQty, "Default part physicalAvailQty");
                AssertEqual("CSM, Bogura (2) - CSM, Rangpur (1)", Step3Aggregator.FormatDestCsms(grps[0].Parts[0].DestCounts), "Aggregated DestCounts");
            });

            test("28. Step3Aggregator BuildBengaliSms updates with part selection changes", delegate
            {
                CsmPhysicalCheckGroup grp = new CsmPhysicalCheckGroup
                {
                    CsmDisplay = "CSM, Nilphamari",
                    OfficerName = "Subrato Mohanto",
                    Parts = new List<Step3PartItem>
                    {
                        new Step3PartItem { SpareCode = "475960", PartsName = "Main PCB Assy", NetQty = 3, Selected = false, Requests = new List<string> { "CSM, Bogura (SR-1)" } },
                        new Step3PartItem { SpareCode = "401233", PartsName = "Power Supply Unit", NetQty = 1, Selected = true, Requests = new List<string> { "CSM, Dhaka (SR-2)" } }
                    }
                };
                string sms = Step3Aggregator.BuildBengaliSms(grp);
                AssertEqual(false, sms.IndexOf("475960", StringComparison.Ordinal) >= 0, "Unchecked part excluded from SMS");
                AssertEqual(true, sms.IndexOf("১. Power Supply Unit (কোড: 401233)", StringComparison.Ordinal) >= 0, "Checked part renumbered to 1");

                grp.Parts[1].Selected = false;
                AssertEqual("", Step3Aggregator.BuildBengaliSms(grp), "All unchecked yields empty SMS");
            });

            test("29. LocalWebAppHost InstallUpdateManifest and DeleteInstalledUpdate rollback", delegate
            {
                string stateFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "update_state.json");
                string backup = File.Exists(stateFile) ? File.ReadAllText(stateFile, Encoding.UTF8) : null;
                try
                {
                    LocalWebAppHost host = new LocalWebAppHost();
                    Dictionary<string, object> manifest = new Dictionary<string, object>();
                    manifest["version"] = "10.35.0-test";
                    manifest["releaseDate"] = "2026-12-16";
                    manifest["releaseNotes"] = new List<object> { "Added test column" };
                    manifest["newColumns"] = new List<object> { new Dictionary<string, object> { { "id", "test_col" }, { "label", "TEST COL" }, { "width", 120 } } };
                    host.InstallUpdateManifest(manifest);

                    Dictionary<string, object> st1 = host.BuildUpdateStateObj();
                    AssertEqual("10.35.0-test", st1["activeVersion"].ToString(), "Installed activeVersion");
                    List<object> cols1 = (List<object>)st1["newColumns"];
                    AssertEqual(1, cols1.Count, "New column added");

                    host.DeleteInstalledUpdate("10.35.0-test");
                    Dictionary<string, object> st2 = host.BuildUpdateStateObj();
                    AssertEqual("10.35.0", st2["activeVersion"].ToString(), "Rolled back activeVersion");
                    List<object> cols2 = (List<object>)st2["newColumns"];
                    AssertEqual(0, cols2.Count, "New column removed on rollback");
                }
                finally
                {
                    if (backup != null) File.WriteAllText(stateFile, backup, Encoding.UTF8);
                    else if (File.Exists(stateFile)) File.Delete(stateFile);
                }
            });

            test("30. LocalWebAppHost BuildStateObject includes updateState and physicalQty key", delegate
            {
                LocalWebAppHost host = new LocalWebAppHost();
                Dictionary<string, object> st = host.BuildStateObject(1, 0, true);
                AssertEqual(true, st.ContainsKey("updateState"), "updateState present in BuildStateObject");
                AssertEqual(true, st.ContainsKey("rows"), "rows present in BuildStateObject");
            });

            logs.Add(string.Format(CultureInfo.InvariantCulture, "Summary: {0} passed, {1} failed.", passed, failed));
            string summaryText = string.Join(Environment.NewLine, logs.ToArray());

            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                File.WriteAllText(reportPath, summaryText, Encoding.UTF8);
            }

            try
            {
                Console.WriteLine(summaryText);
            }
            catch { }

            return failed == 0 ? 0 : 1;
        }

        private static Dictionary<string, object> MakeRow(
            string center, string srNo, string cust, string parts, string spare,
            string instr, int srDur, int ppDur, double cs, double rm, double ns, double safety)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            r["Service Center"] = center;
            r["Service No"] = srNo;
            r["Customer Name"] = cust;
            r["Parts Name"] = parts;
            r["Spare Code"] = spare;
            r["Instruction"] = instr;
            r["SR Duration"] = srDur;
            r["PP Duration"] = ppDur;
            r["CS Available"] = cs;
            r["RM Available"] = rm;
            r["NS Available"] = ns;
            r["Safety Stock"] = safety;
            return r;
        }

        private static void AssertEqual<T>(T expected, T actual, string label)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new Exception(label + ": expected <" + expected + "> but got <" + actual + ">");
            }
        }
    }

    #endregion
}
