//
// Copyright (c) 2010-2020 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
// 

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Sound;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Sound
{
    public class LiteX_I2S_Master : LiteX_I2S, IDisposable
    {
        public LiteX_I2S_Master(IMachine machine, DataFormat format, uint sampleWidthBits, uint samplingRateHz, uint numberOfChannels, uint csrDataWidth = 8) : base(machine, format, sampleWidthBits, samplingRateHz, csrDataWidth: csrDataWidth)
        {
            encoder = new PCMEncoder(sampleWidthBits, samplingRateHz, numberOfChannels, false);
        }

        public void ForceFlush()
        {
            encoder.FlushBuffer();
        }

        public void Dispose()
        {
            encoder.Dispose();
        }

        public void SetBuffering(uint ms)
        {
            encoder.SetBufferingByTime(ms);
        }

        public string Output
        {
            get => encoder.Output;

            set
            {
                encoder.Output = value;
            }
        }

        protected override bool IsReady()
        {
            return (buffer.Count < fifoIrqThreshold);
        }

        // tx_stat: free (2), full (4), empty (5); concatenate_channels (24) stays 0,
        // as concatenated channels are not supported
        protected override uint GetStatus()
        {
            lock(buffer)
            {
                var status = 0u;
                BitHelper.SetBit(ref status, 2, IsReady());
                BitHelper.SetBit(ref status, 4, buffer.Count >= FifoDepth);
                BitHelper.SetBit(ref status, 5, buffer.Count == 0);
                return status;
            }
        }

        protected override void EnqueueSampleInner(uint sample)
        {
            encoder.AcceptSample(sample);
            this.Log(LogLevel.Noisy, "Encoded a sample");
        }

        private readonly PCMEncoder encoder;
    }
}