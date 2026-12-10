//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
using System;
using System.IO;
using System.Net.Sockets;
using System.Text;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Sockets;
using Antmicro.Renode.Storage.VirtIO;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Storage
{
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord)]
    public class VirtIOFSDevice : VirtIOMMIO, IDisposable
    {
        public VirtIOFSDevice(IMachine machine) : base(machine)
        {
            BitHelper.SetBit(ref deviceFeatureBits, (byte)FeatureBits.FSFlagNotification, true);
        }

        public void Dispose()
        {
            fsSocket?.Close();
        }

        public void Create(string fsSocketPath, string tag = "dummyfs",
                                uint numRequestQueues = 1, uint queueSize = 128)
        {
            if(String.IsNullOrEmpty(fsSocketPath))
            {
                throw new RecoverableException("Missing filesystem socket path");
            }
            if(String.IsNullOrEmpty(tag))
            {
                throw new RecoverableException("Missing tag property");
            }
            if(numRequestQueues == 0)
            {
                throw new RecoverableException("num-request-queues property must be larger than 0");
            }
            if(!Misc.IsPowerOfTwo(queueSize))
            {
                throw new RecoverableException("queue-size property must be a power of 2");
            }
            if(queueSize > Virtqueue.QueueMaxSize)
            {
                throw new RecoverableException(String.Format("queue-size property must be {0} or smaller", Virtqueue.QueueMaxSize));
            }

            this.Log(LogLevel.Debug, "Looking for UDS socket in path: {0}", Path.GetFullPath(fsSocketPath));
            var endpoint = new UnixDomainSocketEndPoint(fsSocketPath);
            fsSocket = SocketsManager.Instance.AcquireSocket(this, AddressFamily.Unix, SocketType.Stream, ProtocolType.IP, endpoint, asClient: true);

            StoreTag(tag, this.tag);

            this.queueSize = queueSize;
            this.numRequestQueues = numRequestQueues;
            notifyBufSize = 2 * 255 + 2 * 48; //size of fuse_notify_fsnotify_out
            // https://docs.oasis-open.org/virtio/virtio/v1.2/csd01/virtio-v1.2-csd01.pdf#subsection.5.11.2
            lastQueueIdx = numRequestQueues + 1;
            Virtqueues = new Virtqueue[lastQueueIdx + 1];
            for(int i = 0; i <= lastQueueIdx; i++)
            {
                Virtqueues[i] = new Virtqueue(this, queueSize);
            }
            DefineRegisters();
            UpdateInterrupts();
        }

        public override bool ProcessChain(Virtqueue vqueue)
        {
            if(fsSocket == null)
            {
                return false;
            }
            // Read request from buffers //
            if(!vqueue.TryReadFromBuffers(FuseInHdrLen, out var fuseInHdr))
            {
                this.Log(LogLevel.Error, "Error reading FUSE request header");
                return false;
            }

            this.Log(LogLevel.Debug, "FUSE request header: {0}", Misc.PrettyPrintCollection(fuseInHdr));
            if(!TrySend(fuseInHdr))
            {
                return false;
            }

            var fuseInLen = BitConverter.ToInt32(fuseInHdr, 0);
            if(!vqueue.TryReadFromBuffers(fuseInLen - FuseInHdrLen, out var fuseInData))
            {
                this.Log(LogLevel.Error, "Error reading FUSE request data");
                return false;
            }
            this.Log(LogLevel.Debug, "FUSE request data: {0}", Misc.PrettyPrintCollection(fuseInData));
            if(!TrySend(fuseInData))
            {
                return false;
            }

            var fuseOpCode = (FuseOpCodes)BitConverter.ToInt32(fuseInHdr, 4);
            this.Log(LogLevel.Debug, "FUSE opcode: {0}", fuseOpCode.ToString());
            if(!ExpectResponse(fuseOpCode))
            {
                return true;
            }
            // Read response from UDS //
            var socketHdr = new byte[FuseOutHdrLen];
            if(!TryReceive(socketHdr))
            {
                return false;
            }
            this.Log(LogLevel.Debug, "FUSE response header: {0}", Misc.PrettyPrintCollection(socketHdr));
            if(!vqueue.TryWriteToBuffers(socketHdr))
            {
                this.Log(LogLevel.Error, "Error writing FUSE response header to buffer");
                return false;
            }

            var fuseOutLen = BitConverter.ToInt32(socketHdr, 0);
            if(fuseOutLen > FuseOutHdrLen)
            {
                byte[] socketData = new byte[fuseOutLen-FuseOutHdrLen];
                if(!TryReceive(socketData))
                {
                    return false;
                }
                this.Log(LogLevel.Debug, "FUSE response data: {0}", Misc.PrettyPrintCollection(socketData));
                vqueue.TryWriteToBuffers(socketData);
            }
            return true;
        }

        protected override uint DeviceID => 26;

        private void StoreTag(string tag, byte[] container)
        {
            tag = tag.Substring(0, Math.Min((int)MaxTagLen, tag.Length));
            byte[] toCopy = Encoding.ASCII.GetBytes(tag);
            Array.Copy(toCopy, container, toCopy.Length);
        }

        private void DefineRegisters()
        {
            DefineMMIORegisters();
            Registers.Tag.DefineMany(this, 9, (reg, idx) =>
            {
                reg.WithValueFields(0, 8, 4, FieldMode.Read, name: "tag", valueProviderCallback: (i, _) => tag[idx * 4 + i]);
            });
            Registers.NumRequestQueues.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "num_virtqueues", valueProviderCallback: _ => numRequestQueues);
            Registers.NotifyBufSize.Define(this)
                .WithValueField(0, 32, FieldMode.Read, name: "notify_buf_size", valueProviderCallback: _ => notifyBufSize);
        }

        private bool ExpectResponse(FuseOpCodes opCode) => opCode switch
        {
            FuseOpCodes.FORGET => false,
            FuseOpCodes.BATCH_FORGET => false,
            FuseOpCodes.INTERRUPT => false,
            _ => true,
        };

        private bool TrySend(byte[] data)
        {
            try
            {
                int bytesSent = 0;
                while(bytesSent < data.Length)
                {
                    bytesSent += fsSocket.Send(data, bytesSent, data.Length - bytesSent, SocketFlags.None);
                }
                return true;
            }
            catch(SocketException e)
            {
                this.Log(LogLevel.Error, "Failed to send data on socket: {0}, message: {1}", e.ErrorCode, e.Message);
                return false;
            }
        }

        private bool TryReceive(byte[] data)
        {
            try
            {
                int bytesReceived = 0;
                while(bytesReceived < data.Length)
                {
                    var received = fsSocket.Receive(data, bytesReceived, data.Length - bytesReceived, SocketFlags.None);
                    if(received == 0)
                    {
                        this.Log(LogLevel.Error, "Socket closed ({0} bytes received of expected {1})", bytesReceived, data.Length);
                        return false;
                    }
                    bytesReceived += received;
                }
                return true;
            }
            catch(SocketException e)
            {
                this.Log(LogLevel.Error, "Failed to receive data on socket: {0}, message: {1}", e.ErrorCode, e.Message);
                return false;
            }
        }

        private uint queueSize;
        private Socket fsSocket;
        private uint numRequestQueues;
        private uint notifyBufSize;

        private readonly byte[] tag = new byte[MaxTagLen];

        private const int FuseInHdrLen = 40;
        private const int FuseOutHdrLen = 16;
        private const uint MaxTagLen = 36;

        private enum FeatureBits : byte
        {
            // File System device specific flags
            // https://docs.oasis-open.org/virtio/virtio/v1.2/csd01/virtio-v1.2-csd01.pdf#subsection.5.11.3
            FSFlagNotification = 0,
        }

        private enum Registers : long
        {
            // Configuration space for file system device
            // https://docs.oasis-open.org/virtio/virtio/v1.2/csd01/virtio-v1.2-csd01.pdf#subsubsection.5.11.4.1
            Tag = 0x100,
            NumRequestQueues = 0x124,
            NotifyBufSize = 0x128,
        }

        private enum FuseOpCodes
        {
            LOOKUP             = 1,
            FORGET             = 2,
            GETATTR            = 3,
            SETATTR            = 4,
            READLINK           = 5,
            SYMLINK            = 6,
            MKNOD              = 8,
            MKDIR              = 9,
            UNLINK             = 10,
            RMDIR              = 11,
            RENAME             = 12,
            LINK               = 13,
            OPEN               = 14,
            READ               = 15,
            WRITE              = 16,
            STATFS             = 17,
            RELEASE            = 18,
            FSYNC              = 20,
            SETXATTR           = 21,
            GETXATTR           = 22,
            LISTXATTR          = 23,
            REMOVEXATTR        = 24,
            FLUSH              = 25,
            INIT               = 26,
            OPENDIR            = 27,
            READDIR            = 28,
            RELEASEDIR         = 29,
            FSYNCDIR           = 30,
            GETLK              = 31,
            SETLK              = 32,
            SETLKW             = 33,
            ACCESS             = 34,
            CREATE             = 35,
            INTERRUPT          = 36,
            BMAP               = 37,
            DESTROY            = 38,
            IOCTL              = 39,
            POLL               = 40,
            NOTIFY_REPLY       = 41,
            BATCH_FORGET       = 42,
            FALLOCATE          = 43,
            READDIRPLUS        = 44,
            RENAME2            = 45,
            LSEEK              = 46,
            COPY_FILE_RANGE    = 47,
            SETUPMAPPING       = 48,
            REMOVEMAPPING      = 49,
            SYNCFS             = 50,
            TMPFILE            = 51,
            STATX              = 52,
            COPY_FILE_RANGE_64 = 53,
        }
    }
}
