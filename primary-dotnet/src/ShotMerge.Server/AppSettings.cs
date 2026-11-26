namespace ShotMerge.Server;

/// <summary>持久化的用户设置（保存在工程内 config/app.json）。</summary>
public sealed class AppSettings
{
    public string? ScreenshotRoot { get; set; }
    public string? WorkRoot { get; set; }
    public string? DeviceName { get; set; }
    public string? ListenAddress { get; set; }
    public int? Port { get; set; }
    public string? Token { get; set; }
    public string? GameNameLanguage { get; set; }
    public bool? AutoOrganize { get; set; }
    public bool? AutoStart { get; set; }
    public bool? TutorialShown { get; set; }
    public bool AllowExternalRoot { get; set; }
}
