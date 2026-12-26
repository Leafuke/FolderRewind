/*
 * KnotLink SDK - C#
 * Copyright (c) 2024-2026 KnotLink Contributors
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services.KnotLink
{
    public sealed class OpenSocketResponser : IAsyncDisposable, IDisposable
    {
        private readonly KlTcpClient _client;
        private readonly string _appId;
        private readonly string _openSocketId;
        private readonly string _host;
        private readonly int _port;
        private readonly SemaphoreSlim _slots = new(8);
        private readonly ConcurrentDictionary<string, Task> _inflight = new();
        public Func<string, bool>? SlowRequest { get; init; }
        public Func<string, string>? OnOverloaded { get; init; }

        public Func<string, Task<string>>? OnQuestionAsync { get; set; }
        public Func<Exception, Task>? OnErrorAsync
        {
            get => _client.OnErrorAsync;
            set => _client.OnErrorAsync = value;
        }
        public OpenSocketResponser(
            string appId,
            string openSocketId,
            string host = "127.0.0.1",
            int port = 6378,
            Func<string, Task<string>>? onQuestionAsync = null,
            bool strictUtf8 = false, int sizeLimit = 16 * 1024 * 1024)
        {
            _appId = appId;
            _openSocketId = openSocketId;
            _host = host;
            _port = port;
            OnQuestionAsync = onQuestionAsync;
            _client = new KlTcpClient(strictUtf8:strictUtf8, sizeLimit:sizeLimit);
            _client.OnDataReceivedAsync = HandleDataAsync;
        }

        public async Task InitializeAsync()
        {
            await _client.ConnectAsync(_host, _port).ConfigureAwait(false);
            await RegisterAsync().ConfigureAwait(false);
        }

        private async Task RegisterAsync()
        {
            string key = _appId + "-" + _openSocketId;
            await _client.SendAsync(key).ConfigureAwait(false);
        }

        private async Task HandleDataAsync(string data)
        {
            string[] parts = data.Split(new[] { "&*&" }, 2, StringSplitOptions.None);
            if (parts.Length != 2)
            {
                return;
            }

            string questionId = parts[0];
            string payload = parts[1];

            if (OnQuestionAsync == null)
                throw new InvalidOperationException("OnQuestionAsync callback is not set. Call SetRecvFunc or set OnQuestionAsync before receiving data.");

            if (SlowRequest?.Invoke(payload) == true)
            {
                if (!_slots.Wait(0))
                {
                    await _client.SendAsync(questionId + "&*&" + OnOverloaded!(payload)).ConfigureAwait(false);
                    return;
                }
                var job = Task.Run(() => ReplyAsync(questionId, payload));
                _inflight[questionId] = job;
                _ = ObserveAsync(questionId, job);
                return;
            }
            await ReplyAsync(questionId, payload).ConfigureAwait(false);
        }

        private async Task ObserveAsync(string id, Task job)
        {
            try { await job.ConfigureAwait(false); }
            catch (Exception error) { if (OnErrorAsync != null) await OnErrorAsync(error).ConfigureAwait(false); }
            finally { _inflight.TryRemove(id, out _); _slots.Release(); }
        }

        private async Task ReplyAsync(string questionId, string payload)
        {
            string reply = await OnQuestionAsync!(payload).ConfigureAwait(false);
            string response = questionId + "&*&" + reply;
            await _client.SendAsync(response).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _client.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            try { await Task.WhenAll(_inflight.Values.ToArray()).ConfigureAwait(false); } catch { /* Observed per request. */ }
        }
    }
}
