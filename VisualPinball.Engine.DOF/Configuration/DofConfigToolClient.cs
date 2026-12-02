// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VisualPinball.Engine.DOF.Configuration
{
	/// <summary>
	/// Downloads a cabinet's configuration from the DOF Config Tool with the cabinet's API key, through the Config Tool's
	/// <c>getconfig</c> query: the zip a browser downloads, made from the cabinet's settings on the site. It sends the key
	/// and nothing else, and only when asked.
	/// </summary>
	/// <remarks>
	/// The Config Tool answers an unknown key with 401. Its other query, <c>version</c>, only counts changes of the public
	/// database, not of the user's own cabinet, so it can't tell whether a download would bring anything new.
	/// </remarks>
	public sealed class DofConfigToolClient : IDisposable
	{
		public const string ApiUrl = "https://configtool.vpuniverse.com/api.php";
		/// <summary>Where a download came from, as the configuration's details name it.</summary>
		public const string Origin = "the DOF Config Tool";

		private const int MaxKeyLength = 256;
		private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

		private readonly HttpClient _http;
		private readonly TimeSpan _timeout;

		/// <summary>The largest download taken, in bytes; the importer's limit of a single file.</summary>
		public long MaxBytes { get; set; } = new DofImportLimits().MaxFileBytes;

		/// <param name="userAgent">What the requests say they come from, such as <c>VisualPinballEngine/0.1</c>.</param>
		/// <param name="handler">
		/// What sends the requests, which stays the caller's to dispose; when null, the system's, which follows no redirect
		/// (the key would go along) and takes compressed answers.
		/// </param>
		/// <param name="timeout">How long a download may take from the request to its last byte; a minute when null.</param>
		public DofConfigToolClient(string userAgent, HttpMessageHandler handler = null, TimeSpan? timeout = null)
		{
			_http = handler != null
				? new HttpClient(handler, false)
				: new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate });
			// one deadline for the whole download, the body included, instead of HttpClient's for the headers
			_timeout = timeout ?? RequestTimeout;
			_http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
			if (!string.IsNullOrWhiteSpace(userAgent)) {
				_http.DefaultRequestHeaders.UserAgent.TryParseAdd(userAgent);
			}
		}

		public void Dispose() => _http.Dispose();

		/// <summary>Why a key can't be sent, or null if it can. A key is trimmed first.</summary>
		public static string CheckKey(string key)
		{
			key = key?.Trim() ?? "";
			if (key.Length == 0) {
				return "Enter your cabinet's API key. The DOF Config Tool shows it on its Cabinets page.";
			}
			if (key.Length > MaxKeyLength || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) {
				return "That isn't an API key: a key is one word. Copy it again from the Cabinets page of the DOF Config Tool.";
			}
			return null;
		}

		/// <summary>Downloads the configuration zip of the cabinet whose API key this is.</summary>
		/// <returns>The zip's bytes.</returns>
		/// <exception cref="DofException">The key is refused, the Config Tool can't be reached, or it sent no zip; the message says so for the user.</exception>
		/// <exception cref="OperationCanceledException">The cancellation token was cancelled.</exception>
		public async Task<byte[]> DownloadAsync(string apiKey, CancellationToken cancellation = default)
		{
			var key = apiKey?.Trim() ?? "";
			var problem = CheckKey(key);
			if (problem != null) {
				throw new DofException(DofStatus.InvalidArgument, problem);
			}
			var url = ApiUrl + "?query=getconfig&apikey=" + Uri.EscapeDataString(key);
			using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation)) {
				deadline.CancelAfter(_timeout);
				try {
					return await DownloadAsync(url, key, deadline.Token).ConfigureAwait(false);
				} catch (Exception e) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested
					&& (e is OperationCanceledException || e is ObjectDisposedException || e is IOException || e is HttpRequestException || e is WebException)) {
					throw new DofException(DofStatus.Error, "The DOF Config Tool didn't send the configuration in time. Try again later.");
				} catch (Exception e) when (cancellation.IsCancellationRequested && !(e is OperationCanceledException)) {
					// aborting the response ends a read with whatever the stream throws
					throw new OperationCanceledException(cancellation);
				}
			}
		}

		private async Task<byte[]> DownloadAsync(string url, string key, CancellationToken cancellation)
		{
			HttpResponseMessage response;
			try {
				response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
			} catch (Exception e) when (!cancellation.IsCancellationRequested && (e is HttpRequestException || e is WebException)) {
				throw new DofException(DofStatus.Error, "Could not reach the DOF Config Tool: " + Redact(Innermost(e), key));
			}
			using (response)
			// a body that stops coming doesn't end a read on every runtime: the response is let go of when the time is up
			using (cancellation.Register(response.Dispose)) {
				var status = (int)response.StatusCode;
				if (response.StatusCode == HttpStatusCode.Unauthorized) {
					throw new DofException(DofStatus.InvalidArgument, "The DOF Config Tool doesn't know this API key. Copy it again from its Cabinets page: "
						+ "a key made there anew replaces the old one.");
				}
				if (status == 403 || status == 429 || response.Headers.Contains("cf-mitigated")) {
					throw new DofException(DofStatus.Error, "The DOF Config Tool turned the download away. Download directoutputconfig.zip with your browser "
						+ "and import it below.");
				}
				if (!response.IsSuccessStatusCode) {
					// the status alone: the reason phrase is the server's text
					throw new DofException(DofStatus.Error, $"The DOF Config Tool answered with status {status}. Try again later, or download "
						+ "directoutputconfig.zip with your browser and import it below.");
				}
				if (response.Content.Headers.ContentLength > MaxBytes) {
					throw new DofException(DofStatus.Error, TooLarge());
				}
				byte[] bytes;
				try {
					using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false)) {
						bytes = await ReadAtMost(stream, MaxBytes, cancellation).ConfigureAwait(false);
					}
				} catch (Exception e) when (!cancellation.IsCancellationRequested && (e is IOException || e is HttpRequestException || e is WebException || e is InvalidDataException)) {
					throw new DofException(DofStatus.Error, "The download from the DOF Config Tool broke off: " + Redact(Innermost(e), key));
				}
				// a body cut short by the deadline may read as complete
				cancellation.ThrowIfCancellationRequested();
				if (bytes == null) {
					throw new DofException(DofStatus.Error, TooLarge());
				}
				if (bytes.Length < 4 || bytes[0] != (byte)'P' || bytes[1] != (byte)'K') {
					var said = Said(bytes, key);
					throw new DofException(DofStatus.Error, "The DOF Config Tool sent no configuration" + (said.Length > 0 ? ": " + said : "."));
				}
				if (!HasIni(bytes)) {
					// a zip of the Config Tool always has them: without, the import would keep the ones of before and say it imported
					throw new DofException(DofStatus.Error, "The DOF Config Tool sent a zip without DOF ini files. Check your cabinet's settings in the Config Tool.");
				}
				return bytes;
			}
		}

		private string TooLarge() => $"The download from the DOF Config Tool is larger than {MaxBytes / (1024 * 1024)} MB, more than a configuration is.";

		/// <summary>The stream's bytes, or null if there are more than <paramref name="max"/>.</summary>
		private static async Task<byte[]> ReadAtMost(Stream stream, long max, CancellationToken cancellation)
		{
			using (var memory = new MemoryStream()) {
				var buffer = new byte[81920];
				int read;
				while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) > 0) {
					if (memory.Length + read > max) {
						return null;
					}
					memory.Write(buffer, 0, read);
				}
				return memory.ToArray();
			}
		}

		/// <summary>Whether a zip has a DOF ini file (directoutputconfig.ini or directoutputconfigN.ini) somewhere; false if it isn't one.</summary>
		private static bool HasIni(byte[] bytes)
		{
			try {
				using (var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read)) {
					return zip.Entries.Any(e => e.Name.StartsWith("directoutputconfig", StringComparison.OrdinalIgnoreCase)
						&& e.Name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase));
				}
			} catch (InvalidDataException) {
				return false;
			}
		}

		/// <summary>What a text answer says, short and on one line, such as the Config Tool's API errors.</summary>
		private static string Said(byte[] bytes, string key)
		{
			// all of it, without the key, before it is cut: a cut can't leave a part of the key
			var text = Redact(Encoding.UTF8.GetString(bytes), key);
			if (text.TrimStart().StartsWith("<", StringComparison.Ordinal)) {
				// a web page, not an answer of the API
				return "";
			}
			text = new string(text.Take(300).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
			if (text.Length > 200) {
				text = text.Substring(0, 200) + "…";
			}
			return text;
		}

		private static string Innermost(Exception e)
		{
			while (e.InnerException != null) {
				e = e.InnerException;
			}
			return e.Message;
		}

		/// <summary>A message without the key, should it name the address.</summary>
		private static string Redact(string message, string key)
		{
			if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(key)) {
				return message ?? "";
			}
			return message.Replace(key, "…").Replace(Uri.EscapeDataString(key), "…");
		}
	}
}
