using CommunicationKernel.UI.Wpf.Domain.Models;
using System;

namespace CommunicationKernel.UI.Wpf.Services.Mes;

/// <summary>本次运行中断中，分别累计确认的停机和未观测区间。恢复 RUN 开启新的周期。</summary>
public sealed class DowntimeTracker
{
    public const string None = "—";
    private DateTime? _lastAt;
    private MesState _lastState;
    private bool _seenRun, _sawStop, _sawGap;
    private TimeSpan _stopped, _unobserved;

    public (string Stopped, string Unobserved) Tick(MesState state, DateTime now)
    {
        if (_lastAt is { } previous)
        {
            if (now < previous) now = previous;
            if (_lastState is MesState.Unknown or MesState.Offline) _unobserved += now - previous;
            else if (_seenRun && _lastState is (MesState.Stop or MesState.Alarm)) _stopped += now - previous;
        }
        _lastAt = now;
        _lastState = state;

        if (state == MesState.Run)
        {
            _seenRun = true;
            _stopped = _unobserved = TimeSpan.Zero;
            _sawStop = _sawGap = false;
        }
        else if (state is MesState.Unknown or MesState.Offline) _sawGap = true;
        else if (_seenRun) _sawStop = true;

        return (_sawStop ? Format(_stopped) : None, _sawGap ? Format(_unobserved) : None);
    }

    public string Tick(bool running, DateTime now) => Tick(running ? MesState.Run : MesState.Stop, now).Stopped;

    private static string Format(TimeSpan elapsed) =>
        elapsed.ToString(elapsed.TotalDays >= 1 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss");
}
