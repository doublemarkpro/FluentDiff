using System.Net;
using System.Text;

namespace FluentDiff.Core;

public static partial class ReportExporter
{
    private static async Task WriteHtmlAsync(StreamWriter output, DiffReport report, CancellationToken token)
    {
        static string H(string text) => WebUtility.HtmlEncode(text);
        await output.WriteLineAsync($"""
            <!doctype html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{H(report.Title)} · FluentDiff</title>
            <style>{Style}</style>
            </head>
            <body><main>
            <header>
              <div class="bar"><strong><span class="mark" aria-hidden="true"></span>FluentDiff</strong>
              <time datetime="{report.CreatedAt:O}">{Timestamp(report)}</time></div>
              <h1>{H(report.Title)}</h1>
              <dl class="sources">
                <div><dt>左侧</dt><dd>{H(report.LeftName)}</dd></div>
                <div><dt>右侧</dt><dd>{H(report.RightName)}</dd></div>
              </dl>
            </header>
            """.AsMemory(), token).ConfigureAwait(false);
        if (report.Description.Length > 0)
            await output.WriteLineAsync($"<p>{H(report.Description)}</p>".AsMemory(), token).ConfigureAwait(false);

        if (report.Summary.Count > 0)
        {
            await output.WriteLineAsync("<dl class=\"summary\" aria-label=\"比较概览\">").ConfigureAwait(false);
            foreach (var (key, value) in report.Summary)
                await output.WriteLineAsync($"<div><dt>{H(key)}</dt><dd>{H(value)}</dd></div>".AsMemory(), token)
                    .ConfigureAwait(false);
            await output.WriteLineAsync("</dl>").ConfigureAwait(false);
        }

        var line = new StringBuilder();
        foreach (var table in report.Tables)
        {
            token.ThrowIfCancellationRequested();
            line.Clear().Append("<section><div class=\"scroll\"><table><caption>")
                .Append(H(table.Title)).Append("</caption><thead><tr>");
            foreach (var title in table.Columns)
                line.Append("<th scope=\"col\">").Append(H(title)).Append("</th>");
            line.Append("</tr></thead><tbody>");
            await output.WriteLineAsync(line, token).ConfigureAwait(false);

            long count = 0;
            foreach (var row in CheckedRows(table, token))
            {
                line.Clear().Append("<tr>");
                foreach (var cell in row)
                    line.Append("<td>").Append(H(cell)).Append("</td>");
                line.Append("</tr>");
                await output.WriteLineAsync(line, token).ConfigureAwait(false);
                count++;
            }
            await output.WriteLineAsync($"</tbody></table></div><small>共 {count} 条记录</small></section>".AsMemory(), token)
                .ConfigureAwait(false);
        }

        await output.WriteLineAsync("</main></body></html>").ConfigureAwait(false);
    }

    // Classic and Ocean colors from FluentFind. The whole document is local,
    // including the brand mark. Print in high contrast without relying on ink fills.
    private const string Style = """
        :root {
          color-scheme: light dark;
          --page: #f4f5f7; --paper: #fff; --stripe: #f7f8fa; --head: #e0f0fc;
          --ink: #1a1b1d; --muted: #535a65; --accent: #0067b9; --rule: #d9e0e8;
        }
        @media (prefers-color-scheme: dark) {
          :root {
            --page: #0d2035; --paper: #0f2238; --stripe: #142940; --head: #1c3851;
            --ink: #e5f6ff; --muted: #b1cde2; --accent: #63d6ff; --rule: #304961;
          }
        }
        * { box-sizing: border-box }
        body {
          margin: 0; color: var(--ink); background: var(--page); font-variant-numeric: tabular-nums;
          font: 14px/1.6 "Segoe UI Variable Text","Segoe UI","Microsoft YaHei UI",sans-serif;
        }
        main { margin: 32px auto; max-width: 1160px; background: var(--paper); padding: clamp(20px,4vw,52px) }
        .bar, .bar strong { display: flex; align-items: center; flex-wrap: wrap; gap: 8px }
        .bar { justify-content: space-between; border-bottom: 1px solid var(--rule); padding-bottom: 15px }
        .bar strong { font-size: 16px; font-weight: 600 }
        .mark { position: relative; width: 24px; height: 24px }
        .mark::before, .mark::after {
          position: absolute; color: white; width: 15px; height: 18px; border-radius: 4px;
          text-align: center; font: bold 14px/16px "Segoe UI",sans-serif;
        }
        .mark::before { content: "−"; background: linear-gradient(145deg,#35b9ff,#1556c3) }
        .mark::after { content: "+"; background: linear-gradient(145deg,#22c6af,#00878a); right: 1px; bottom: 0 }
        time, small, dt { color: var(--muted); font-size: 13px }
        h1 { font-size: clamp(22px,3vw,29px); line-height: 1.35; margin: 24px 0 18px }
        h1, caption, td, th, dd, dt, p { white-space: pre-wrap; overflow-wrap: anywhere; unicode-bidi: isolate }
        dl { margin: 0; display: grid; gap: 14px }
        dd { margin: 3px 0 0; font-weight: 600 }
        .sources { grid-template-columns: repeat(2,minmax(0,1fr)) }
        .sources div { padding-left: 13px; border-left: 3px solid var(--accent) }
        .sources div + div { border-color: #00878a }
        .sources dd { font-size: 16px }
        p { margin: 18px 0; color: var(--muted) }
        .summary {
          grid-template-columns: repeat(auto-fit,minmax(116px,1fr)); background: var(--stripe);
          padding: 16px 20px; border-radius: 7px; margin: 20px 0;
        }
        .summary dd { color: var(--accent); font-size: 18px }
        section { margin-top: 25px }
        .scroll { overflow-x: auto }
        table { width: 100%; border-collapse: collapse; font-size: 13px }
        caption { text-align: left; font-size: 18px; font-weight: 600; padding-bottom: 10px }
        th, td { min-width: 6em; text-align: left; vertical-align: top; padding: 9px 12px; border-bottom: 1px solid var(--rule) }
        th { background: var(--head); font-weight: 600 }
        tbody tr:nth-child(even) { background: var(--stripe) }
        tbody tr:hover { background: var(--head) }
        small { display: block; margin-top: 8px; text-align: right }
        @media screen and (max-width: 640px) {
          main { margin: 0 }
          .sources { grid-template-columns: 1fr }
        }
        @media print {
          @page { margin: 14mm }
          :root { color-scheme: light; --paper: white; --page: white; --rule: #999; --ink: black; --muted: #333; --accent: black }
          main { padding: 0; margin: 0 }
          .mark { display: none }
          .summary, th, tbody tr:nth-child(even) { background: none }
          .summary { padding: 0 }
          .scroll { overflow: visible }
          table { font-size: 9pt; table-layout: fixed }
          th, td { min-width: 0; padding: 4pt }
          tr, header, dl { break-inside: avoid }
          caption { break-after: avoid }
          thead { display: table-header-group }
        }
        """;
}
