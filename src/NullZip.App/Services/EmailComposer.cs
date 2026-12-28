using System.IO;
using System.Runtime.InteropServices;
using NullZip.Core.Integration;

namespace NullZip.App.Services;

public enum EmailDraftOutcome
{
    /// <summary>The MAPI compose window was opened by the default mail client.</summary>
    Composed,
    /// <summary>The user closed the compose window without sending; no fallback is needed.</summary>
    UserCancelled,
    /// <summary>MAPI was unavailable, so a mailto draft was opened without the attachment.</summary>
    FallbackOpened,
    /// <summary>Neither MAPI nor the mailto fallback could be opened.</summary>
    Failed
}

/// <summary>
/// Opens the user's default mail client with a finished archive attached. Uses Simple MAPI
/// (<c>MAPISendMailW</c>) on a dedicated STA thread so the compose dialog never blocks the app,
/// and falls back to a <c>mailto:</c> draft when no MAPI client is available.
/// </summary>
public static class EmailComposer
{
    private const uint MapiLogonUi = 0x00000001;
    private const uint MapiDialog = 0x00000008;
    private const uint MapiSuccess = 0;
    private const uint MapiUserAbort = 1;
    private const int SwShowNormal = 1;
    private const uint CoinitApartmentThreaded = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct MapiFileDescW
    {
        public uint ulReserved;
        public uint flFlags;
        public uint nPosition;
        public IntPtr lpszPathName;
        public IntPtr lpszFileName;
        public IntPtr lpFileType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MapiMessageW
    {
        public uint ulReserved;
        public IntPtr lpszSubject;
        public IntPtr lpszNoteText;
        public IntPtr lpszMessageType;
        public IntPtr lpszDateReceived;
        public IntPtr lpszConversationID;
        public uint flFlags;
        public IntPtr lpOriginator;
        public uint nRecipCount;
        public IntPtr lpRecips;
        public uint nFileCount;
        public IntPtr lpFiles;
    }

    [DllImport("mapi32.dll", EntryPoint = "MAPISendMailW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MapiSendMailW(
        IntPtr lhSession,
        IntPtr ulUIParam,
        ref MapiMessageW lpMessage,
        uint flFlags,
        uint ulReserved);

    [DllImport("shell32.dll", EntryPoint = "ShellExecuteW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ShellExecuteW(
        IntPtr hwnd,
        string? lpOperation,
        string lpFile,
        string? lpParameters,
        string? lpDirectory,
        int nShowCmd);

    [DllImport("ole32.dll", EntryPoint = "CoInitializeEx", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", EntryPoint = "CoUninitialize", ExactSpelling = true)]
    private static extern void CoUninitialize();

    /// <summary>
    /// Returns the archive and, for split outputs, every companion volume file in order.
    /// </summary>
    public static IReadOnlyList<string> ResolveAttachments(string? outputPath, bool splitVolumes) =>
        EmailDraft.ResolveAttachments(outputPath, splitVolumes);

    /// <summary>Builds the mailto URI used when Simple MAPI is unavailable.</summary>
    public static string BuildMailtoUri(string? subject) => EmailDraft.BuildMailtoUri(subject);

    /// <summary>
    /// Opens a compose draft with the supplied attachments. Never throws; the returned outcome
    /// tells the caller whether MAPI handled the request, the user cancelled, or the fallback ran.
    /// </summary>
    public static Task<EmailDraftOutcome> ComposeAsync(
        IReadOnlyList<string> attachments,
        string subject,
        IntPtr ownerHandle,
        string? mailtoOwnerDirectory = null)
    {
        var result = new TaskCompletionSource<EmailDraftOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (attachments.Count == 0)
        {
            result.SetResult(EmailDraftOutcome.Failed);
            return result.Task;
        }

        var thread = new Thread(() =>
        {
            EmailDraftOutcome outcome;
            var comInitialized = false;
            try
            {
                // Simple MAPI clients such as Outlook may use COM internally; the dedicated thread
                // is already an STA, so make that explicit for the MAPI call only.
                try
                {
                    var hr = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
                    comInitialized = hr >= 0;
                }
                catch
                {
                    comInitialized = false;
                }

                uint code;
                try
                {
                    code = SendViaMapi(attachments, subject, ownerHandle);
                }
                catch
                {
                    code = uint.MaxValue;
                }

                if (code == MapiSuccess)
                {
                    outcome = EmailDraftOutcome.Composed;
                }
                else if (code == MapiUserAbort)
                {
                    outcome = EmailDraftOutcome.UserCancelled;
                }
                else
                {
                    outcome = OpenMailtoFallback(subject, mailtoOwnerDirectory)
                        ? EmailDraftOutcome.FallbackOpened
                        : EmailDraftOutcome.Failed;
                }
            }
            catch
            {
                outcome = EmailDraftOutcome.Failed;
            }
            finally
            {
                if (comInitialized)
                {
                    try
                    {
                        CoUninitialize();
                    }
                    catch
                    {
                        // Ignore COM teardown failures on the worker thread.
                    }
                }
            }

            result.TrySetResult(outcome);
        })
        {
            IsBackground = true,
            Name = "NullZip email composer"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static uint SendViaMapi(IReadOnlyList<string> attachments, string subject, IntPtr ownerHandle)
    {
        var allocated = new List<IntPtr>();
        IntPtr AllocString(string value)
        {
            var pointer = Marshal.StringToHGlobalUni(value);
            allocated.Add(pointer);
            return pointer;
        }

        try
        {
            var subjectPointer = AllocString(subject ?? string.Empty);
            var notePointer = AllocString(string.Empty);

            var fileDescriptorSize = Marshal.SizeOf<MapiFileDescW>();
            var filesPointer = IntPtr.Zero;
            if (attachments.Count > 0)
            {
                filesPointer = Marshal.AllocHGlobal(fileDescriptorSize * attachments.Count);
                allocated.Add(filesPointer);
                for (var index = 0; index < attachments.Count; index++)
                {
                    var path = attachments[index];
                    var descriptor = new MapiFileDescW
                    {
                        lpszPathName = AllocString(path),
                        lpszFileName = AllocString(Path.GetFileName(path))
                    };
                    Marshal.StructureToPtr(descriptor, filesPointer + index * fileDescriptorSize, fDeleteOld: false);
                }
            }

            var message = new MapiMessageW
            {
                lpszSubject = subjectPointer,
                lpszNoteText = notePointer,
                nFileCount = (uint)attachments.Count,
                lpFiles = filesPointer
            };

            return MapiSendMailW(IntPtr.Zero, ownerHandle, ref message, MapiLogonUi | MapiDialog, 0);
        }
        finally
        {
            foreach (var pointer in allocated)
            {
                Marshal.FreeHGlobal(pointer);
            }
        }
    }

    private static bool OpenMailtoFallback(string subject, string? workingDirectory)
    {
        try
        {
            var uri = BuildMailtoUri(subject);
            var result = ShellExecuteW(
                IntPtr.Zero,
                "open",
                uri,
                null,
                string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                SwShowNormal);
            return result != IntPtr.Zero && result.ToInt64() > 32;
        }
        catch
        {
            return false;
        }
    }
}
