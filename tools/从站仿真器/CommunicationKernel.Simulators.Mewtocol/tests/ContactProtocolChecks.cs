using System;
using System.Reflection;
using System.Windows.Forms;

class ContactProtocolChecks {
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    static int checks;
    static Form form;
    static Type formType;
    static MethodInfo process;

    static string Bcc(string text) {
        byte value = 0;
        foreach (char c in text) value ^= (byte)c;
        return value.ToString("X2");
    }
    static void Check(bool condition, string name) {
        if (!condition) throw new Exception("FAIL: " + name);
        checks++;
        Console.WriteLine("PASS: " + name);
    }
    static string Request(string command, string suffix = "**") {
        string payload = "%01#" + command;
        return (string)process.Invoke(form, new object[] { payload + (suffix == "BCC" ? Bcc(payload) : suffix) });
    }
    static void Expect(string command, string responseBody, string name) {
        string payload = "%01$" + responseBody;
        Check(Request(command) == payload + Bcc(payload), name);
    }
    static void Error(string command, string name) {
        string response = Request(command);
        Check(response != null && response.StartsWith("%01!", StringComparison.Ordinal) &&
            response.Substring(response.Length - 2) == Bcc(response.Substring(0, response.Length - 2)), name);
    }
    [STAThread]
    static void Main(string[] args) {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        formType = Assembly.LoadFrom(args[0]).GetType("MEWTOCOL_Slave.MainForm", true);
        using (form = (Form)Activator.CreateInstance(formType)) {
            var timer = (Timer)formType.GetField("_uiTimer", Private).GetValue(form);
            timer.Stop();
            process = formType.GetMethod("ProcessFrame", Private);
            Expect("RCCR00110011", "RC0000", "captured RCC request reads zero word");
            Expect("WCSR01191", "WC", "single write R119 ON");
            Expect("RCSR0119", "RC1", "single read shares R119 state");
            Expect("RCCR00110011", "RC0002", "R119 is word 11 bit 9, low byte first");

            var contactText = (TextBox)formType.GetField("_txtCtKey", Private).GetValue(form);
            var contactOn = (CheckBox)formType.GetField("_chkCtOn", Private).GetValue(form);
            contactText.Text = "R119";
            contactOn.Checked = false;
            formType.GetMethod("ApplyContact", Private).Invoke(form, null);
            Expect("RCCR00110011", "RC0000", "UI R119 OFF updates block read");
            contactText.Text = "00119";
            contactOn.Checked = true;
            formType.GetMethod("ApplyContact", Private).Invoke(form, null);
            Expect("RCSR0119", "RC1", "UI padded R119 ON updates single read");

            Expect("WCCR0010001134120180", "WC", "write two words with distinct byte patterns");
            Expect("RCCR00100011", "RC34120180", "block read preserves word and byte order");
            Expect("RCSR0102", "RC1", "block write updates low-byte bit");
            Expect("RCSR010A", "RC0", "hex bit A decodes correctly");
            Expect("RCSR011F", "RC1", "block write updates bit F");
            Expect("RCSR0110", "RC1", "block write updates next word bit 0");
            contactText.Text = "010A";
            contactOn.Checked = true;
            formType.GetMethod("ApplyContact", Private).Invoke(form, null);
            Expect("RCCR00100010", "RC3416", "UI short hex contact aliases normalized key");

            Error("WCCR00100011FFFFZZZZ", "invalid second word rejected");
            Expect("RCCR00100011", "RC34160180", "invalid block write makes no partial changes");
            Expect("WCSY01191", "WC", "other contact area write");
            Expect("RCCY00110011", "RC0002", "other area block read");
            Expect("RCCR00110011", "RC0180", "contact areas remain independent");
            Expect("RCST0123", "RC0", "timer point accepts decimal address");
            Error("WCSX01191", "read-only contact area rejected for writing");
            Error("RCCQ00110011", "unknown contact area rejected");
            Error("RCCR00120011", "reversed range rejected");
            Error("RCCR+0110011", "signed address rejected");
            Error("RCCR0011001", "short range rejected");
            Error("RCCR001100110", "trailing command data rejected");
            Error("WCCR0011001100", "short write data rejected");
            Error("WCCR0011001100000000", "excess write data rejected");
            Error("RCSR01G9", "non-decimal word address rejected");
            Error("RCSR011Z", "invalid hex bit rejected");
            Error("RCCR00000027", "read exceeding single-frame capacity rejected");
            Error("WCCR00000024" + new string('0', 100), "oversized write rejected");
            string maxResponse = Request("RCCR00000026");
            Check(maxResponse.Length + 1 == 117 && maxResponse.StartsWith("%01$RC", StringComparison.Ordinal),
                "27-word response fits percent-frame size limit");
            Expect("RDD0010000100", "RD0000", "DT read remains supported");
            timer.Dispose();
        }
        Console.WriteLine("PASS: " + checks + " contact protocol checks");
    }
}
