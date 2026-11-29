using System.Globalization;
using System.Security.Cryptography;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SmartEnergyApi.Data;
using SmartEnergyApi.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace SmartEnergyApi.Services;

/// <summary>Builds the weekly / monthly consumption report of a user and e-mails it (English or Arabic).</summary>
public class ReportService
{
    private readonly AppDbContext _db;
    private readonly TariffService _tariff;
    private readonly CardService _card;
    private readonly EmailService _email;
    private readonly int _utcOffset;
    private readonly ILogger<ReportService> _log;
    private readonly byte[] _linkKey;

    public ReportService(AppDbContext db, TariffService tariff, CardService card, EmailService email, IConfiguration config, ILogger<ReportService> log)
    {
        _log = log;
        _linkKey = Encoding.UTF8.GetBytes((config["Jwt:Secret"] ?? "smart-energy") + "|pdf-link");
        _db = db;
        _tariff = tariff;
        _card = card;
        _email = email;
        // Egypt is UTC+2 (UTC+3 in summer): used for day boundaries and the dates shown in the e-mail.
        _utcOffset = int.TryParse(config["Reports:UtcOffsetHours"], out var h) ? h : 2;
    }

    public bool MailConfigured => _email.IsConfigured;

    private record Sample(int DeviceId, DateTime Ts, double Power);
    private record DeviceRow(string Name, string Room, double Kwh);

    private class ReportData
    {
        public string Period = "weekly";
        public DateTime Start, End;
        public double Kwh, PrevKwh, Cost, Price;
        public List<DeviceRow> Devices = new();
        public List<(string Label, double Kwh)> Buckets = new();
        public bool HasCard;
        public double CardBalance;
        public int Tier;
        public double TierPrice;
    }

    private DateTime Local(DateTime utc) => utc.AddHours(_utcOffset);

    /// <param name="mtd">Monthly report only: true = this month so far (manual "send now"), false = the previous full month.</param>
    public async Task SendReportAsync(User user, string period, bool mtd, string lang)
    {
        var data = await CollectAsync(user, period, mtd);
        // The same report is also attached as a PDF. If the PDF cannot be built, the e-mail is still sent without it.
        byte[]? pdf = null;
        try { pdf = RenderPdf(data, lang); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not build the PDF report"); }
        var (subject, html) = Render(data, lang, pdf != null);
        await _email.SendAsync(user.Email, subject, html,
            pdf == null ? null : new EmailAttachment(PdfFileName(data), pdf, "application/pdf"));
    }

    /// <summary>The PDF report for the app's download button (monthly = this month so far).</summary>
    public async Task<(string FileName, byte[] Bytes)> BuildPdfAsync(User user, string period, string lang)
    {
        var data = await CollectAsync(user, period, mtd: true);
        return (PdfFileName(data), RenderPdf(data, lang));
    }

    private string PdfFileName(ReportData d) =>
        "energy-report-" + d.Period + "-" + Local(d.End).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".pdf";

    // ---- short-lived download links: the app asks for a token, then opens /api/reports/pdf/{token} in the browser ----
    public string CreatePdfToken(int userId, string period, string lang)
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var payload = Base64Url(Encoding.UTF8.GetBytes($"{userId}|{period}|{lang}|{exp}"));
        return payload + "." + Base64Url(HMACSHA256.HashData(_linkKey, Encoding.UTF8.GetBytes(payload)));
    }

    public bool TryReadPdfToken(string? token, out int userId, out string period, out string lang)
    {
        userId = 0; period = "weekly"; lang = "en";
        var parts = (token ?? "").Split('.');
        if (parts.Length != 2) return false;
        var expected = Base64Url(HMACSHA256.HashData(_linkKey, Encoding.UTF8.GetBytes(parts[0])));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(parts[1]))) return false;
        string text;
        try { text = Encoding.UTF8.GetString(FromBase64Url(parts[0])); } catch { return false; }
        var f = text.Split('|');
        if (f.Length != 4 || !int.TryParse(f[0], out userId) || !long.TryParse(f[3], out var exp)) return false;
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return false;
        period = f[1] == "monthly" ? "monthly" : "weekly";
        lang = f[2] == "ar" ? "ar" : "en";
        return true;
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    private async Task<ReportData> CollectAsync(User user, string period, bool mtd)
    {
        var now = DateTime.UtcNow;
        DateTime start, end;
        double bucketDays;
        if (period == "weekly")
        {
            end = now;
            start = now.AddDays(-7);
            bucketDays = 1;
        }
        else
        {
            var thisMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            if (mtd) { start = thisMonth; end = now; }
            else { start = thisMonth.AddMonths(-1); end = thisMonth; }
            bucketDays = 7;
        }
        var span = end - start;
        var prevStart = start - span;
        var bucketCount = Math.Max(1, (int)Math.Ceiling(span.TotalDays / bucketDays));

        var devices = await _db.Devices.Where(d => d.UserId == user.Id).ToListAsync();
        var ids = devices.Select(d => d.Id).ToList();
        var samples = await _db.Readings
            .Where(r => ids.Contains(r.DeviceId) && r.Timestamp >= prevStart && r.Timestamp < end)
            .Select(r => new Sample(r.DeviceId, r.Timestamp, r.Power))
            .ToListAsync();

        double cur = 0, prev = 0;
        var perDevice = new Dictionary<int, double>();
        var buckets = new double[bucketCount];
        foreach (var g in samples.GroupBy(s => s.DeviceId))
        {
            var list = g.OrderBy(s => s.Ts).ToList();
            for (int i = 1; i < list.Count; i++)
            {
                var hours = (list[i].Ts - list[i - 1].Ts).TotalHours;
                if (hours <= 0 || hours > 6) continue;
                var kwh = (list[i - 1].Power + list[i].Power) / 2.0 / 1000.0 * hours;
                var ts = list[i].Ts;
                if (ts >= start)
                {
                    cur += kwh;
                    perDevice[g.Key] = perDevice.GetValueOrDefault(g.Key) + kwh;
                    var bi = (int)((ts - start).TotalDays / bucketDays);
                    if (bi >= 0 && bi < bucketCount) buckets[bi] += kwh;
                }
                else
                {
                    prev += kwh;
                }
            }
        }

        var data = new ReportData { Period = period, Start = start, End = end, Kwh = cur, PrevKwh = prev };

        // Cost: a full month is priced tier by tier; a week uses the price of the tier the user is in now.
        var tierNow = await _tariff.GetTierPosAsync(user.MonthKwh);
        data.Tier = tierNow.Index + 1;
        data.TierPrice = tierNow.Price;
        data.Cost = period == "monthly" ? await _tariff.EstimateCostAsync(cur) : cur * tierNow.Price;
        data.Price = cur > 0 ? data.Cost / cur : tierNow.Price;

        data.Devices = devices
            .Select(d => new DeviceRow(d.Name, d.Room, perDevice.GetValueOrDefault(d.Id)))
            .Where(r => r.Kwh > 0)
            .OrderByDescending(r => r.Kwh)
            .ToList();

        for (int i = 0; i < bucketCount; i++)
        {
            var bStart = start.AddDays(i * bucketDays);
            var bEnd = i == bucketCount - 1 ? end : start.AddDays((i + 1) * bucketDays);
            var label = period == "weekly"
                ? Local(bStart).ToString("MM-dd", CultureInfo.InvariantCulture)
                : Local(bStart).ToString("MM-dd", CultureInfo.InvariantCulture) + " → " + Local(bEnd.AddSeconds(-1)).ToString("MM-dd", CultureInfo.InvariantCulture);
            data.Buckets.Add((label, buckets[i]));
        }

        var card = await _card.GetSummaryAsync(user.Id);
        data.HasCard = card.HasCard;
        data.CardBalance = card.Balance;
        return data;
    }

    private static string N(double v, string f = "0.00") => v.ToString(f, CultureInfo.InvariantCulture);
    private static string E(string s) => WebUtility.HtmlEncode(s);

    private (string Subject, string Html) Render(ReportData d, string lang, bool hasPdf = false)
    {
        var ar = lang == "ar";
        string T(string en, string arText) => ar ? arText : en;

        var title = d.Period == "weekly"
            ? T("Your weekly energy report", "تقرير الاستهلاك الأسبوعي")
            : T("Your monthly energy report", "تقرير الاستهلاك الشهري");
        var range = Local(d.Start).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " → " + Local(d.End).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var subject = "Smart Energy — " + title + " (" + range + ")";

        string change = "";
        if (d.PrevKwh > 0)
        {
            var pct = (d.Kwh - d.PrevKwh) / d.PrevKwh * 100;
            var color = pct > 0 ? "#dc2626" : "#16a34a";
            var arrow = pct > 0 ? "▲" : "▼";
            change = $"<div style=\"font-size:13px;color:{color};margin-top:4px\">{arrow} {N(Math.Abs(pct), "0")}% {E(T("vs previous period", "مقارنة بالفترة السابقة"))}</div>";
        }

        var sb = new StringBuilder();
        sb.Append($"<div dir=\"{(ar ? "rtl" : "ltr")}\" style=\"font-family:Arial,Helvetica,sans-serif;background:#f3f4f6;padding:20px\">");
        sb.Append("<div style=\"max-width:560px;margin:auto;background:#ffffff;border-radius:14px;padding:22px;color:#111827\">");
        sb.Append($"<h2 style=\"margin:0 0 4px 0;color:#0b2a4a\">{E(title)}</h2>");
        sb.Append($"<div style=\"font-size:13px;color:#6b7280;margin-bottom:16px\">{E(T("Period", "الفترة"))}: {E(range)}</div>");

        sb.Append("<table style=\"width:100%;border-collapse:collapse;margin-bottom:18px\"><tr>");
        sb.Append($"<td style=\"background:#eff6ff;border-radius:10px;padding:14px;width:50%\"><div style=\"font-size:12px;color:#6b7280\">{E(T("Total consumption", "إجمالي الاستهلاك"))}</div>");
        sb.Append($"<div style=\"font-size:24px;font-weight:bold;color:#1d4ed8\">{N(d.Kwh)} {E(T("kWh", "ك.و.س"))}</div>{change}</td>");
        sb.Append("<td style=\"width:10px\"></td>");
        sb.Append($"<td style=\"background:#ecfdf5;border-radius:10px;padding:14px;width:50%\"><div style=\"font-size:12px;color:#6b7280\">{E(T("Estimated cost", "التكلفة التقديرية"))}</div>");
        sb.Append($"<div style=\"font-size:24px;font-weight:bold;color:#047857\">{N(d.Cost)} {E(T("EGP", "جنيه"))}</div></td>");
        sb.Append("</tr></table>");

        if (d.Kwh <= 0)
        {
            sb.Append($"<p style=\"color:#6b7280\">{E(T("No consumption was recorded in this period.", "لا يوجد استهلاك مسجّل في هذه الفترة."))}</p>");
        }
        else
        {
            sb.Append($"<h3 style=\"margin:18px 0 8px 0;font-size:15px\">{E(T("By device", "حسب الجهاز"))}</h3>");
            sb.Append("<table style=\"width:100%;border-collapse:collapse;font-size:13px\">");
            sb.Append($"<tr style=\"color:#6b7280\"><td style=\"padding:6px 0\">{E(T("Device", "الجهاز"))}</td><td>{E(T("kWh", "ك.و.س"))}</td><td>{E(T("Cost (EGP)", "التكلفة (جنيه)"))}</td><td>%</td></tr>");
            foreach (var r in d.Devices)
            {
                var share = r.Kwh / d.Kwh;
                var name = r.Room.Length > 0 ? r.Name + " · " + r.Room : r.Name;
                sb.Append($"<tr style=\"border-top:1px solid #e5e7eb\"><td style=\"padding:7px 0\">{E(name)}</td><td>{N(r.Kwh)}</td><td>{N(d.Cost * share)}</td><td>{N(share * 100, "0")}%</td></tr>");
            }
            sb.Append("</table>");

            var max = Math.Max(d.Buckets.Max(b => b.Kwh), 0.0001);
            sb.Append($"<h3 style=\"margin:18px 0 8px 0;font-size:15px\">{E(d.Period == "weekly" ? T("By day", "حسب اليوم") : T("By week", "حسب الأسبوع"))}</h3>");
            sb.Append("<table style=\"width:100%;border-collapse:collapse;font-size:13px\">");
            foreach (var b in d.Buckets)
            {
                var w = (int)Math.Round(b.Kwh / max * 100);
                sb.Append($"<tr><td style=\"padding:4px 0;width:34%;color:#6b7280\">{E(b.Label)}</td>");
                sb.Append($"<td><div style=\"background:#3b82f6;height:8px;border-radius:4px;width:{w}%\"></div></td>");
                sb.Append($"<td style=\"width:22%;text-align:{(ar ? "left" : "right")}\">{N(b.Kwh)} {E(T("kWh", "ك.و.س"))}</td></tr>");
            }
            sb.Append("</table>");
        }

        sb.Append($"<h3 style=\"margin:18px 0 8px 0;font-size:15px\">{E(T("Your tariff", "تعريفتك"))}</h3>");
        sb.Append($"<div style=\"font-size:13px\">{E(T("Tariff tier", "شريحة التعريفة"))} {d.Tier} · {N(d.TierPrice)} {E(T("EGP/kWh", "جنيه/ك.و.س"))}</div>");
        if (d.HasCard)
            sb.Append($"<div style=\"font-size:13px;margin-top:4px\">{E(T("Card balance left", "المتبقي في الكارت"))}: <b>{N(d.CardBalance)} {E(T("EGP", "جنيه"))}</b></div>");

        if (hasPdf)
            sb.Append($"<p style=\"font-size:12px;color:#374151;margin-top:16px\">{E(T("The same report is attached to this e-mail as a PDF.", "نسخة PDF من نفس التقرير مرفقة بهذه الرسالة."))}</p>");
        sb.Append($"<p style=\"font-size:11px;color:#9ca3af;margin-top:20px\">{E(T("Estimates based on your plug readings, not an official bill.", "تقديرات مبنية على قراءات الفيشات وليست فاتورة رسمية."))}</p>");
        sb.Append("</div></div>");
        return (subject, sb.ToString());
    }

    // ---------------- PDF ----------------
    private static IContainer PdfHead(IContainer c) => c.Background("#eff6ff").Padding(6).DefaultTextStyle(x => x.SemiBold());
    private static IContainer PdfCell(IContainer c) => c.BorderBottom(1).BorderColor("#e5e7eb").Padding(6);

    private byte[] RenderPdf(ReportData d, string lang)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var ar = lang == "ar";
        string T(string en, string arText) => ar ? arText : en;
        var kwhU = T("kWh", "ك.و.س");
        var egp = T("EGP", "جنيه");
        var title = d.Period == "weekly"
            ? T("Your weekly energy report", "تقرير الاستهلاك الأسبوعي")
            : T("Your monthly energy report", "تقرير الاستهلاك الشهري");
        var range = Local(d.Start).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " - " + Local(d.End).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return Document.Create(doc =>
        {
            doc.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(36);
                page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(11).FontColor("#111827"));
                if (ar) page.ContentFromRightToLeft(); else page.ContentFromLeftToRight();

                page.Header().Column(h =>
                {
                    h.Item().Text("Smart Energy").FontSize(10).FontColor("#6b7280");
                    h.Item().Text(title).FontSize(22).Bold().FontColor("#0b2a4a");
                    h.Item().PaddingBottom(8).Text(T("Period", "الفترة") + ": " + range).FontSize(10).FontColor("#6b7280");
                });

                page.Content().PaddingVertical(8).Column(col =>
                {
                    col.Spacing(14);

                    col.Item().Row(row =>
                    {
                        row.RelativeItem().Background("#eff6ff").Padding(14).Column(c =>
                        {
                            c.Item().Text(T("Total consumption", "إجمالي الاستهلاك")).FontSize(10).FontColor("#6b7280");
                            c.Item().Text(N(d.Kwh) + " " + kwhU).FontSize(20).Bold().FontColor("#1d4ed8");
                            if (d.PrevKwh > 0)
                            {
                                var pct = (d.Kwh - d.PrevKwh) / d.PrevKwh * 100;
                                c.Item().Text((pct > 0 ? "+" : "-") + N(Math.Abs(pct), "0") + "% " + T("vs previous period", "مقارنة بالفترة السابقة"))
                                    .FontSize(10).FontColor(pct > 0 ? "#dc2626" : "#16a34a");
                            }
                        });
                        row.ConstantItem(12);
                        row.RelativeItem().Background("#ecfdf5").Padding(14).Column(c =>
                        {
                            c.Item().Text(T("Estimated cost", "التكلفة التقديرية")).FontSize(10).FontColor("#6b7280");
                            c.Item().Text(N(d.Cost) + " " + egp).FontSize(20).Bold().FontColor("#047857");
                        });
                    });

                    if (d.Kwh <= 0)
                    {
                        col.Item().Text(T("No consumption was recorded in this period.", "لا يوجد استهلاك مسجّل في هذه الفترة.")).FontColor("#6b7280");
                    }
                    else
                    {
                        col.Item().Text(T("By device", "حسب الجهاز")).FontSize(14).Bold();
                        col.Item().Table(t =>
                        {
                            t.ColumnsDefinition(c => { c.RelativeColumn(4); c.RelativeColumn(2); c.RelativeColumn(2); c.RelativeColumn(1); });
                            t.Header(h =>
                            {
                                h.Cell().Element(PdfHead).Text(T("Device", "الجهاز"));
                                h.Cell().Element(PdfHead).Text(kwhU);
                                h.Cell().Element(PdfHead).Text(T("Cost (EGP)", "التكلفة (جنيه)"));
                                h.Cell().Element(PdfHead).Text("%");
                            });
                            foreach (var r in d.Devices)
                            {
                                var share = r.Kwh / d.Kwh;
                                var name = r.Room.Length > 0 ? r.Name + " - " + r.Room : r.Name;
                                t.Cell().Element(PdfCell).Text(name);
                                t.Cell().Element(PdfCell).Text(N(r.Kwh));
                                t.Cell().Element(PdfCell).Text(N(d.Cost * share));
                                t.Cell().Element(PdfCell).Text(N(share * 100, "0") + "%");
                            }
                        });

                        col.Item().Text(d.Period == "weekly" ? T("By day", "حسب اليوم") : T("By week", "حسب الأسبوع")).FontSize(14).Bold();
                        var max = Math.Max(d.Buckets.Max(b => b.Kwh), 0.0001);
                        col.Item().Column(bc =>
                        {
                            foreach (var b in d.Buckets)
                            {
                                var w = Math.Clamp((int)Math.Round(b.Kwh / max * 100), 1, 99);
                                bc.Item().PaddingVertical(3).Row(r =>
                                {
                                    r.ConstantItem(120).Text(b.Label.Replace("→", "-")).FontColor("#6b7280");
                                    r.RelativeItem().PaddingTop(4).Row(bar =>
                                    {
                                        bar.RelativeItem(w).Height(8).Background("#3b82f6");
                                        bar.RelativeItem(100 - w).Height(8);
                                    });
                                    r.ConstantItem(90).PaddingHorizontal(6).Text(N(b.Kwh) + " " + kwhU);
                                });
                            }
                        });
                    }

                    col.Item().Text(T("Your tariff", "تعريفتك")).FontSize(14).Bold();
                    col.Item().Text(T("Tariff tier", "شريحة التعريفة") + " " + d.Tier + " - " + N(d.TierPrice) + " " + T("EGP/kWh", "جنيه/ك.و.س"));
                    if (d.HasCard)
                        col.Item().Text(T("Card balance left", "المتبقي في الكارت") + ": " + N(d.CardBalance) + " " + egp).SemiBold();
                });

                page.Footer().Column(f =>
                {
                    f.Item().AlignCenter().Text(T("Estimates based on your plug readings, not an official bill.", "تقديرات مبنية على قراءات الفيشات وليست فاتورة رسمية."))
                        .FontSize(9).FontColor("#9ca3af");
                    f.Item().AlignCenter().Text(t =>
                    {
                        t.DefaultTextStyle(x => x.FontSize(9).FontColor("#9ca3af"));
                        t.CurrentPageNumber();
                        t.Span(" / ");
                        t.TotalPages();
                    });
                });
            });
        }).GeneratePdf();
    }
}
