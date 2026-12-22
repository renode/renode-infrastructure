using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.SPI;

namespace Antmicro.Renode.Peripherals.Wireless
{
    public class LR2021 : ISPICSPeripheral
    {
        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case 0:
                ChipSelectActive = !value;
                break;
            case 1:
                if(!value && !inReset)
                {
                    Reset();
                }
                inReset = !value;
                break;
            default:
                this.Log(LogLevel.Error, "Unexpected GPIO input {0}", number);
                break;
            }
        }

        public void FinishTransmission()
        {
        }

        public void Reset()
        {
            BUSY.Unset();
            DIO5.Unset();
        }

        public byte TransmitSelected(byte data)
        {
            if(inReset)
            {
                this.Log(LogLevel.Warning, "Ignoring byte 0x{0:X2} received while in reset", data);
                return 0xFF;
            }

            this.Log(LogLevel.Noisy, "Received byte 0x{0:X2}", data);
            return data;
        }

        public bool ChipSelectActive { get; set; }

        public GPIO BUSY { get; } = new GPIO();

        public GPIO DIO5 { get; } = new GPIO();

        private bool inReset;
    }
}
