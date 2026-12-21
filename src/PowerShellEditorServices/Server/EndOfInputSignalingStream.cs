// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.PowerShell.EditorServices.Server
{
    /// <summary>
    /// A read-only view of the protocol input stream that reports when the client has closed it: a read
    /// returned no bytes, or failed. The server uses it to end a session whose exit notification was lost.
    /// </summary>
    internal sealed class EndOfInputSignalingStream : Stream
    {
        private readonly Stream _inner;
        private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly ILogger _logger;

        public EndOfInputSignalingStream(Stream inner, ILogger logger)
        {
            _inner = inner;
            _logger = logger;
        }

        /// <summary>Completes when the input has ended. It never faults.</summary>
        public Task Ended => _ended.Task;

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return SignalIfEnded(_inner.Read(buffer, offset, count), count);
            }
            catch (Exception exception)
            {
                SignalFailure(exception);
                throw;
            }
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try
            {
                return SignalIfEnded(await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false), count);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                SignalFailure(exception);
                throw;
            }
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void SignalFailure(Exception exception)
        {
            if (_ended.TrySetResult(true) && exception is IOException or ObjectDisposedException)
            {
                _logger.LogWarning(exception, "Language server input stream failed.");
            }
        }

        private int SignalIfEnded(int bytesRead, int count)
        {
            if (bytesRead == 0 && count > 0 && _ended.TrySetResult(true))
            {
                _logger.LogInformation("Language server input stream ended.");
            }

            return bytesRead;
        }
    }
}
