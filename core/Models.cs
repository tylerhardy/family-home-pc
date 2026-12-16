using System.Text.Json;

namespace PcAgent;

sealed record Config(string url, string token);

sealed class Req { public string? kind { get; set; } public double at { get; set; } }

sealed class Cmd { public long id { get; set; } public string action { get; set; } = ""; public JsonElement value { get; set; } public bool brief { get; set; } }

sealed class Sess
{
    public string id { get; set; } = "";
    public string? kid { get; set; }
    public double start { get; set; }
    public string state { get; set; } = "running";        // running, paused or grace
    public double allowed_s { get; set; }
    public double counted_s { get; set; }
    public double left_s { get; set; }
    public double? grace_left_s { get; set; }
    public List<string> apps { get; set; } = new();
}

sealed record AppInfo(string exe, int pid, string title, string? name);

sealed class Rules
{
    public List<string> kids { get; set; } = new();
    public int session_weekday { get; set; } = 30;
    public int session_weekend { get; set; } = 60;
    public int grace_minutes { get; set; } = 5;
    public int idle_seconds { get; set; } = 120;
    public List<string> browsers { get; set; } = new();
    public List<string> free_apps { get; set; } = new();
    public bool weekly_summary { get; set; } = true;
}

sealed class SessRow
{
    public string? kid { get; set; }
    public string? pc { get; set; }
    public double start { get; set; }
    public double end { get; set; }
    public string why { get; set; } = "";
    public double counted_s { get; set; }
}

sealed class ParentInfo
{
    public Rules settings { get; set; } = new();
    public Dictionary<string, double> week { get; set; } = new();
    public Dictionary<string, double> today { get; set; } = new();
    public List<SessRow> sessions { get; set; } = new();
    public string? update { get; set; }
}

sealed class PinRec { public string salt { get; set; } = ""; public int iter { get; set; } public string hash { get; set; } = ""; }

sealed class Reply
{
    public Sess? session { get; set; }
    public Req? request { get; set; }
    public List<Cmd> commands { get; set; } = new();
    public int grace_minutes { get; set; } = 5;
    public List<string> kids { get; set; } = new();
    public int default_minutes { get; set; } = 30;
    public PinRec? pin { get; set; }
    public ParentInfo? parent { get; set; }
    public bool counting { get; set; } = true;
}
