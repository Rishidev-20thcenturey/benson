using System.Text;
using Benson.Core.Models;

namespace Benson.Core.Networking;

/// <summary>
/// Incremental JSON state-machine scanner that emits complete <see cref="ActionStep"/> objects from a streamed
/// root-level <c>"actions": [ {...}, {...} ]</c> tool-call payload the moment each object's closing <c>}</c> arrives.
/// Halts further emission on the first decode failure so post-stream index alignment remains exact.
/// </summary>
public sealed class StreamingActionScanner
{
    /// <summary>
    /// Maximum number of characters buffered for a single streamed action object (2M chars).
    /// Exceeding this cap halts further streaming emission cleanly.
    /// </summary>
    public const int MaxActionBufferChars = 2 * 1024 * 1024;

    private enum Phase
    {
        ScanningRoot,
        ReadingKey,
        AwaitingActionsColon,
        AwaitingActionsArray,
        InsideActionsArray,
        CapturingActionObject,
        FinishedActionsArray
    }

    private Phase _phase = Phase.ScanningRoot;
    private int _rootBraceDepth;
    private bool _inString;
    private bool _escaped;
    private readonly StringBuilder _currentKey = new(16);
    private readonly StringBuilder _actionBuffer = new(256);
    private int _actionBraceDepth;

    /// <summary>
    /// Total number of complete <see cref="ActionStep"/> objects emitted since creation or the last <see cref="Reset"/>.
    /// </summary>
    public int EmittedCount { get; private set; }

    /// <summary>
    /// Resets the scanner to its initial state for reuse.
    /// </summary>
    public void Reset()
    {
        _phase = Phase.ScanningRoot;
        _rootBraceDepth = 0;
        _inString = false;
        _escaped = false;
        _currentKey.Clear();
        _actionBuffer.Clear();
        _actionBraceDepth = 0;
        EmittedCount = 0;
    }

    /// <summary>
    /// Feeds the next partial JSON delta string, invoking <paramref name="onActionReady"/> for each newly completed action.
    /// </summary>
    public void Feed(string delta, Action<ActionStep> onActionReady)
    {
        if (string.IsNullOrEmpty(delta) || _phase == Phase.FinishedActionsArray)
            return;

        foreach (char ch in delta)
        {
            switch (_phase)
            {
                case Phase.FinishedActionsArray:
                    return;

                case Phase.ScanningRoot:
                    ProcessScanningRoot(ch);
                    break;

                case Phase.ReadingKey:
                    if (_escaped)
                    {
                        if (_currentKey.Length <= 8)
                            _currentKey.Append(ch);
                        _escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        _escaped = true;
                    }
                    else if (ch == '"')
                    {
                        _phase = _currentKey.Length == 7 && _currentKey.ToString() == "actions"
                            ? Phase.AwaitingActionsColon
                            : Phase.ScanningRoot;
                    }
                    else if (_currentKey.Length <= 8)
                    {
                        _currentKey.Append(ch);
                    }
                    break;

                case Phase.AwaitingActionsColon:
                    if (char.IsWhiteSpace(ch))
                        continue;
                    if (ch == ':')
                    {
                        _phase = Phase.AwaitingActionsArray;
                    }
                    else
                    {
                        _phase = Phase.ScanningRoot;
                        ProcessScanningRoot(ch);
                    }
                    break;

                case Phase.AwaitingActionsArray:
                    if (char.IsWhiteSpace(ch))
                        continue;
                    if (ch == '[')
                    {
                        _phase = Phase.InsideActionsArray;
                    }
                    else
                    {
                        _phase = Phase.ScanningRoot;
                        ProcessScanningRoot(ch);
                    }
                    break;

                case Phase.InsideActionsArray:
                    if (char.IsWhiteSpace(ch) || ch == ',')
                        continue;
                    if (ch == '{')
                    {
                        _actionBuffer.Clear();
                        _actionBuffer.Append('{');
                        _actionBraceDepth = 1;
                        _inString = false;
                        _escaped = false;
                        _phase = Phase.CapturingActionObject;
                    }
                    else
                    {
                        // Closing ']' or any unexpected non-object element halts further emission.
                        _phase = Phase.FinishedActionsArray;
                    }
                    break;

                case Phase.CapturingActionObject:
                    if (_actionBuffer.Length >= MaxActionBufferChars)
                    {
                        _actionBuffer.Clear();
                        _phase = Phase.FinishedActionsArray;
                        return;
                    }
                    _actionBuffer.Append(ch);
                    if (_inString)
                    {
                        if (_escaped)
                            _escaped = false;
                        else if (ch == '\\')
                            _escaped = true;
                        else if (ch == '"')
                            _inString = false;
                    }
                    else
                    {
                        if (ch == '"')
                        {
                            _inString = true;
                        }
                        else if (ch == '{')
                        {
                            _actionBraceDepth++;
                        }
                        else if (ch == '}')
                        {
                            _actionBraceDepth--;
                            if (_actionBraceDepth == 0)
                            {
                                string rawAction = _actionBuffer.ToString();
                                _actionBuffer.Clear();
                                if (JarvisPrompts.TryDecodeActionStep(rawAction, out ActionStep? step))
                                {
                                    EmittedCount++;
                                    _phase = Phase.InsideActionsArray;
                                    onActionReady(step!);
                                }
                                else
                                {
                                    // Stop streaming further actions so post-stream skip(EmittedCount) stays index-aligned.
                                    _phase = Phase.FinishedActionsArray;
                                    return;
                                }
                            }
                        }
                    }
                    break;
            }
        }
    }

    private void ProcessScanningRoot(char ch)
    {
        if (_inString)
        {
            if (_escaped)
                _escaped = false;
            else if (ch == '\\')
                _escaped = true;
            else if (ch == '"')
                _inString = false;
            return;
        }

        if (ch == '{')
        {
            _rootBraceDepth++;
        }
        else if (ch == '}')
        {
            if (_rootBraceDepth > 0)
                _rootBraceDepth--;
        }
        else if (ch == '"')
        {
            if (_rootBraceDepth == 1)
            {
                _currentKey.Clear();
                _escaped = false;
                _phase = Phase.ReadingKey;
            }
            else
            {
                _inString = true;
            }
        }
    }
}
