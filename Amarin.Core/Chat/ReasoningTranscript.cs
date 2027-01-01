using System.Text;

namespace Amarin.Core;

/// <summary>Открытый текст одного запроса. Поток дописывает, интерфейс читает только при раскрытии.</summary>
internal sealed class ReasoningTranscript
{
    private readonly StringBuilder _text = new();
    private readonly Lock _gate = new();

    public void Append(string part)
    {
        lock (_gate)
        {
            _text.Append(part);
        }
    }

    public string ReadFrom(int offset)
    {
        lock (_gate)
        {
            return _text.ToString(offset, _text.Length - offset);
        }
    }
}
