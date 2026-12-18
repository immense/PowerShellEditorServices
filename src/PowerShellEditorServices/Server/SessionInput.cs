// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.PowerShell.EditorServices.Server
{
    internal sealed class SessionInput : Stream
    {
        private readonly Stream _input;
        private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly ILogger _logger;

        internal SessionInput(Stream input, ILogger logger)
        {
            _input = input;
            _logger = logger;
        }

        internal Task Ended => _ended.Task;

        public override int Read(byte[] buffer, int offset, int count) =>
            Observe(_input.Read(buffer, offset, count), count);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try
            {
                return Observe(await _input.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false), count);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                if (ex is IOException)
                {
                    _logger.LogWarning(ex, "Failed to read language server session input.");
                }

                _ended.TrySetResult(true);
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                {
                    _input.Dispose();
                }
            }
            finally
            {
                base.Dispose(disposing);
            }
        }

        private int Observe(int read, int count)
        {
            if (read == 0 && count > 0)
            {
                _ended.TrySetResult(true);
            }

            return read;
        }

        public override bool CanRead => _input.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
