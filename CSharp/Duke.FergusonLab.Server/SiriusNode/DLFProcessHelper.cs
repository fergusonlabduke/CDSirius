//-----------------------------------------------------------------------------
// Copyright (c) 2026, Lee Ferguson Lab @ Duke
// All rights reserved
//-----------------------------------------------------------------------------

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Thermo.Magellan.Core.Logging;
using Thermo.Magellan.Utilities;

namespace Duke.FergusonLab.Server.SiriusNode
{
	/// <summary>
	/// This helper allows to execute external process while providing a safe way to cancel it.
	/// </summary>
    public class DLFProcessHelper
    {
		// get main logger
	    private static readonly ILog Log = LogManager.GetLogger();

	    /// <summary>
	    /// Executes the external process synchronously.
	    /// </summary>
	    /// <param name="fullPathExecutable">The full path to main executable.</param>
	    /// <param name="fullPathWorkingDir">The full path to working dir.</param>
	    /// <param name="executableArguments">The executable argument string.</param>
	    /// <param name="fullPathKillSwitch">The full path kill switch file.</param>
	    /// <param name="outputDataDelegate">The delegate, which receives all standard output.</param>
	    /// <param name="errorDataDelegate">The delegate, which receives all error output.</param>
	    /// <param name="cancellationWait">The time in milliseconds to wait for process to cancel itself.</param>
	    /// <param name="cancellationToken">The cancellation token to stop the process from outside.</param>
	    /// <returns>The process exit code.</returns>
	    public static int ExecuteProcess(
			string fullPathExecutable,
			string fullPathWorkingDir,
			string executableArguments,
			string fullPathKillSwitch,
			Action<object, DataReceivedEventArgs> outputDataDelegate,
			Action<object, DataReceivedEventArgs> errorDataDelegate,
			int cancellationWait = 5000,
			CancellationToken cancellationToken = default)
		{
			// assert essential params
			ArgumentHelper.AssertStringNotNullOrEmpty(fullPathExecutable, nameof(fullPathExecutable));
			ArgumentHelper.AssertNotNull(executableArguments, nameof(executableArguments));

			// init process
			var process = new Process
			{
				StartInfo =
				{
					FileName = fullPathExecutable,
					WorkingDirectory = fullPathWorkingDir,
					Arguments = executableArguments,
					RedirectStandardError = true,
					RedirectStandardOutput = true,
					UseShellExecute = false,
					CreateNoWindow = true,
					WindowStyle = ProcessWindowStyle.Hidden
				}
			};

			// log process
			Log?.Debug($"Running process [{process.StartInfo.FileName}] in working directory [{process.StartInfo.WorkingDirectory}] with arguments [{process.StartInfo.Arguments}]");
			
			// init output/error handlers
			var outputDataHandler = DLFProcessHelper.ComposeEventHandler(process, outputDataDelegate);
			var errorDataHandler = DLFProcessHelper.ComposeEventHandler(process, errorDataDelegate);

			// start process and handle cancellation request
			try
			{
				// attach handlers
				if (outputDataHandler != null) process.OutputDataReceived += outputDataHandler;
				if (errorDataHandler != null) process.ErrorDataReceived += errorDataHandler;
				
				// start process
				try
				{
					process.Start();
				}

				// handle error
				catch (InvalidOperationException ex)
				{
					Log?.Error(ex.Data + Environment.NewLine);
					throw;
				}

				// start listening for output/error
				process.BeginOutputReadLine();
				process.BeginErrorReadLine();

				// wait for process to finish
				WaitProcess(process, cancellationToken);
				Log?.Info($"{fullPathExecutable} finished with exit code {process.ExitCode}.");
			}

			// handle cancellation
			catch (OperationCanceledException ex)
			{
				CancelProcess(process, outputDataHandler, errorDataHandler, fullPathKillSwitch, cancellationWait);
				throw;
			}

			// handle errors
			catch (Exception ex)
			{
				Log?.Error($"The following exception is raised during the execution of \"{process.StartInfo.FileName}\":", ex);
				throw;
			}

			// make sure process is finished
			finally
			{
				if (process.HasExited == false)
				{
					KillProcess(process, outputDataHandler, errorDataHandler);
				}
			}

			// return exit code
			return process.ExitCode;
		}

		/// <summary>
		/// Waits until the process is finished or cancelled.
		/// </summary>
		private static void WaitProcess(
			Process process,
			CancellationToken cancellationToken)
		{
			using (var safeWaitHandle = new SafeWaitHandle(process.Handle, false))
			{
				using (var manualResetEvent = new ManualResetEvent(false))
				{
					manualResetEvent.SafeWaitHandle = safeWaitHandle;
					if (WaitHandle.WaitAny(new WaitHandle[2]
					    {
						    manualResetEvent,
						    cancellationToken.WaitHandle
					    }) == 1)
					{
						throw new OperationCanceledException();
					}
				}
			}
		}

		/// <summary>
		/// Creates a kill-switch to cancel the process and remove attached data handlers.
		/// </summary>
		private static void CancelProcess(
			Process process,
			DataReceivedEventHandler outputDataHandler,
			DataReceivedEventHandler errorDataHandler,
			string fullPathKillSwitch,
			int cancellationWait)
		{
			Log.WarnFormat("The job has been aborted, cancelling process {0}.", process.StartInfo.FileName);

			// check if exited
			if (process.HasExited)
			{
				return;
			}

			// kill directly
			if (fullPathKillSwitch.IsNullOrEmpty())
			{
				KillProcess(process, outputDataHandler, errorDataHandler);
				return;
			}

			// create kill-switch
			try
			{
				Log?.Debug($"Creating kill-switch file \"{fullPathKillSwitch}\"");
				File.WriteAllText(fullPathKillSwitch, "cancel");
			}

			// error creating kill-switch
			catch (Exception ex)
			{
				Log?.Error($"Creating kill-switch file \"{fullPathKillSwitch}\" failed:", ex);
				KillProcess(process, outputDataHandler, errorDataHandler);
				return;
			}

			// wait for graceful shutdown
			if (process.WaitForExit(cancellationWait) == false)
			{
				KillProcess(process, outputDataHandler, errorDataHandler);
			}
		}

		/// <summary>
		/// Kills the process and removes attached data handlers.
		/// </summary>
		private static void KillProcess(
			Process process,
			DataReceivedEventHandler outputDataHandler,
			DataReceivedEventHandler errorDataHandler)
		{
			Log.WarnFormat("The job has been aborted, killing process {0}.", process.StartInfo.FileName);
			
			process.OutputDataReceived -= outputDataHandler;
			process.ErrorDataReceived -= errorDataHandler;
			process.Kill();
		}

		/// <summary>
		/// Creates data-received event handler.
		/// </summary>
		private static DataReceivedEventHandler ComposeEventHandler(
			Process process,
			Action<object, DataReceivedEventArgs> dataReceivedDelegate = null)
		{
			// init handler
			DataReceivedEventHandler handler = null;
			
			// add action
			if (dataReceivedDelegate != null)
				handler = (sender, args) =>
				{
					try
					{
						dataReceivedDelegate(sender, args);
					}
					catch (Exception ex)
					{
						Log.Error("Failed to execute the data received action.", ex);
					}
				};

			return handler;
		}
	}
}
