using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using YALCY.Udp;

namespace YALCY.Lighting;

    public class BeatPattern : LightingPattern
    {
        private readonly bool _continuous;
        private int _patternIndex;
        private readonly (LightingCommand color, byte data)[] _patternList;
        private readonly float _cyclesPerBeat;
        private CancellationTokenSource _cancellationTokenSource;

        public BeatPattern((LightingCommand, byte)[] patternList, float cyclesPerBeat, bool continuous = true)
        {
            _continuous = continuous;
            _patternList = patternList;
            _cyclesPerBeat = cyclesPerBeat;
            _cancellationTokenSource = new CancellationTokenSource();
        }

        public override void Enable()
        {
            _patternIndex = 0;
            _cancellationTokenSource = new CancellationTokenSource();
            Task.Run(async () =>
            {
                while (!_cancellationTokenSource.Token.IsCancellationRequested)
                {
                    LightingOutput.Publish(_patternList[_patternIndex].color, _patternList[_patternIndex].data);
                    _patternIndex++;

                    // Some beat patterns are not continuous (single fire), so we need to kill them after they've run once
                    // otherwise they pile up.
                    if (!_continuous && _patternIndex == _patternList.Length)
                    {
                        KillSelf();
                    }

                    if (_patternIndex >= _patternList.Length)
                    {
                        _patternIndex = 0;
                    }

                    var stepsPerBeats = _patternList.Length * _cyclesPerBeat;
                    var bpm = UdpIntake.BeatsPerMinute.Value;
                    var secondsPerBeat = bpm > 0 ? 60f / bpm : 0.5f;
                    await Task.Delay(TimeSpan.FromSeconds(  secondsPerBeat / stepsPerBeats   ), cancellationToken: _cancellationTokenSource.Token);
                }
            });
        }

        public override void KillSelf()
        {
            _cancellationTokenSource?.Cancel();
        }
    }

    public class ListenPattern : LightingPattern
    {
        private readonly ListenTypes _listenType;
        private int _patternIndex;
        private readonly (LightingCommand color, byte data)[] _patternList;
        private readonly bool _flash;
        private readonly bool _inverse;
        private bool _enabled;

        public ListenPattern((LightingCommand color, byte data)[] patternList, ListenTypes listenType,
            bool flash = false, bool inverse = false)
        {
            _flash = flash;
            _patternList = patternList;
            _listenType = listenType;
            _inverse = inverse;
        }

        public override void Enable()
        {
            UdpIntake.OnBeat += HandleBeatlineEvent;
            UdpIntake.OnKeyFrame += HandleKeyFrameEvent;
            UdpIntake.OnDrum += HandleDrumEvent;

            _patternIndex = 0;
            _enabled = true;
            if (!_inverse) return;
            LightingOutput.Publish(_patternList[_patternIndex].color, _patternList[_patternIndex].data);
            _patternIndex++;

            if (_patternIndex >= _patternList.Length)
            {
                _patternIndex = 0;
            }
        }

        private void HandleBeatlineEvent(byte eventName)
        {
            if (!_enabled)
            {
                return;
            }

            if (((_listenType & ListenTypes.MajorBeat) == 0 || eventName != (byte)Udp.UdpIntake.BeatByte.Measure) &&
                ((_listenType & ListenTypes.MinorBeat) == 0 || eventName != (byte)Udp.UdpIntake.BeatByte.Strong))
            {
                return;
            }

            ProcessEvent();
        }

        private void HandleDrumEvent(byte eventName)
        {
            if (!_enabled)
            {
                return;
            }

            if ((_listenType & ListenTypes.RedFretDrums) == 0 || (eventName &  (byte)Udp.UdpIntake.DrumNotesByte.RedDrum) == 0)
            {
                return;
            }

            ProcessEvent();
        }

        public void HandleKeyFrameEvent(byte eventName)
        {
            if (!_enabled)
            {
                return;
            }

            if ((_listenType & ListenTypes.Next) == 0 || eventName != (byte)Udp.UdpIntake.KeyFrameByte.KeyframeNext)
            {
                return;
            }

            ProcessEvent();
        }

        private void ProcessEvent()
        {
            // This might be a bug in the official stage kit code. Instead of turning off the strobe as soon as cue
            // changes, if the cue listens for something, it only turns off the strobe on the first event of it.
            // To make that happen, strobe off would have to be here and removed from the master controller as well as
            // added to the lighting event switch case for all the non-listening cues.

            if (_inverse)
            {
                LightingOutput.Publish(_patternList[_patternIndex].color, None);
            }
            else
            {
                LightingOutput.Publish(_patternList[_patternIndex].color, _patternList[_patternIndex].data);
            }

            if (_flash)
            {
                var e = OnFlash();
            }

            _patternIndex++;

            if (_patternIndex >= _patternList.Length)
            {
                _patternIndex = 0;
            }
        }

        private async Task OnFlash()
        {
            // I wonder if this should be beat based instead of time based. like 1/2 a beat or something.
            // But a really fast song would be bad looking.
            await Task.Delay(200);
            if (_inverse)
            {
                LightingOutput.Publish(_patternList[_patternIndex].color,
                    _patternList[_patternIndex].data);
            }
            else
            {
                LightingOutput.Publish(_patternList[_patternIndex].color, None);
            }
        }

        public override void KillSelf()
        {
            _enabled = false;
            Udp.UdpIntake.OnBeat -= HandleBeatlineEvent;
            Udp.UdpIntake.OnKeyFrame -= HandleKeyFrameEvent;
            Udp.UdpIntake.OnDrum -= HandleDrumEvent;
        }
    }

    /// <summary>
    /// Lights all 8 positions in one colour (a set of Stage Kit colours), with one position dark that moves
    /// every step. After each full sweep the colour advances to the next entry of the list.
    /// </summary>
    public class RainbowChasePattern : LightingPattern
    {
        private static readonly LightingCommand[] StageKitColors =
        {
            LightingCommand.RedLeds,
            LightingCommand.YellowLeds,
            LightingCommand.GreenLeds,
            LightingCommand.BlueLeds,
        };

        private readonly LightingCommand[][] _colors;
        private readonly float _secondsPerSweep;
        private CancellationTokenSource _cancellationTokenSource = new();

        public RainbowChasePattern(LightingCommand[][] colors, float secondsPerSweep)
        {
            _colors = colors;
            _secondsPerSweep = secondsPerSweep;
        }

        public override void Enable()
        {
            _cancellationTokenSource = new CancellationTokenSource();
            _ = RunAsync(_cancellationTokenSource.Token);
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            var step = 0;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var darkPosition = step % 8;
                    var color = _colors[(step / 8) % _colors.Length];
                    var mask = (byte)(All & ~(1 << darkPosition));

                    // Switch the new colour's LEDs on before the old ones off, so a colour change
                    // never passes through a blackout.
                    foreach (var led in StageKitColors.Where(c => Array.IndexOf(color, c) >= 0))
                    {
                        LightingOutput.Publish(led, mask);
                    }

                    foreach (var led in StageKitColors.Where(c => Array.IndexOf(color, c) < 0))
                    {
                        LightingOutput.Publish(led, None);
                    }

                    step = (step + 1) % (8 * _colors.Length);
                    await Task.Delay(TimeSpan.FromSeconds(_secondsPerSweep / 8), cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // Cue changed.
            }
        }

        public override void KillSelf()
        {
            _cancellationTokenSource.Cancel();
        }
    }

    public class TimedPattern : LightingPattern
    {
        private readonly float _seconds;
        private int _patternIndex;
        private readonly (LightingCommand color, byte data)[] _patternList;
        private CancellationTokenSource _cancellationTokenSource;

        public TimedPattern((LightingCommand, byte)[] patternList, float seconds)
        {
            // Token only for timed events
            _cancellationTokenSource = new CancellationTokenSource();
            _seconds = seconds;
            _patternList = patternList;
        }

        public override void Enable()
        {
            _patternIndex = 0;
            _cancellationTokenSource = new CancellationTokenSource();
            var e = TimedCircleCoroutine(_cancellationTokenSource.Token);
        }

        private async Task TimedCircleCoroutine(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                LightingOutput.Publish(_patternList[_patternIndex].color,
                    _patternList[_patternIndex].data);

                await Task.Delay(TimeSpan.FromSeconds(_seconds / _patternList.Length), cancellationToken: cancellationToken);

                _patternIndex++;

                if (_patternIndex >= _patternList.Length)
                {
                    _patternIndex = 0;
                }
            }
        }

        public override void KillSelf()
        {
            _cancellationTokenSource?.Cancel();
        }
    }
