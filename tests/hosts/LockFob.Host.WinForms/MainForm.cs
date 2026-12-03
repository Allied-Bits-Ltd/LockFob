// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Drawing;
using System.Windows.Forms;
using LockFob.Host.Ui;

namespace LockFob.Host.WinForms;

/// <summary>A small real window; once shown, the UI thread runs every scenario, writes the report and closes it.</summary>
internal sealed class MainForm : Form
{
    private readonly UiHost _host;

    public MainForm(UiHost host)
    {
        _host = host;
        Text = "LockFob WinForms host";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(0, 0);
        ClientSize = new Size(320, 80);
        Controls.Add(new Label { Text = "Running LockFob host scenarios...", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter });
        Shown += OnShown;
    }

    /// <summary>Shown without stealing the focus.</summary>
    protected override bool ShowWithoutActivation => true;

    private async void OnShown(object? sender, EventArgs e)
    {
        await _host.RunAsync(StartTimer);
        Close();
    }

    private static IDisposable StartTimer(TimeSpan interval, Action tick)
    {
        var timer = new System.Windows.Forms.Timer { Interval = (int)interval.TotalMilliseconds };
        timer.Tick += (_, _) => tick();
        timer.Start();
        return new DisposeAction(() =>
        {
            timer.Stop();
            timer.Dispose();
        });
    }
}
