using System.IO;
using System.Text.RegularExpressions;

namespace LingNote;

internal enum ExportNoteKind { Classroom, Enhanced }

internal sealed record ExportNote(string CourseId,string Title,ExportNoteKind Kind,string Markdown);
internal sealed record ExportFailure(string FileName,string Message);
internal sealed record NoteExportResult(int Written,IReadOnlyList<ExportFailure> Failures);

internal static class BulkNoteExport
{
    public static IReadOnlyList<ExportNote> Collect(IEnumerable<Course> courses)
    {
        var notes=new List<ExportNote>();
        foreach(var course in courses)
        {
            if(!string.IsNullOrWhiteSpace(course.Note))
                notes.Add(new(course.Id,course.Title,ExportNoteKind.Classroom,course.Note));
            if(!string.IsNullOrWhiteSpace(course.EnhancedNote))
                notes.Add(new(course.Id,course.Title,ExportNoteKind.Enhanced,course.EnhancedNote));
        }
        return notes;
    }

    public static NoteExportResult Write(string destination,IReadOnlyList<ExportNote> notes)
    {
        var failures=new List<ExportFailure>();
        int written=0;
        foreach(var note in notes)
        {
            var label=note.Kind==ExportNoteKind.Classroom?"课堂笔记":"精编笔记";
            var stem=SafeName(note.Title,"笔记")+"_"+label;
            try
            {
                WriteNewFile(destination,stem,note.Markdown);
                written++;
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException)
            {
                failures.Add(new(stem+".md",error.Message));
            }
        }
        return new(written,failures);
    }

    private static readonly char[] InvalidNameChars=Path.GetInvalidFileNameChars();
    private static readonly Regex DeviceName=new(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

    private static string SafeName(string value,string fallback)
    {
        var name=new string(value.Select(character=>InvalidNameChars.Contains(character)?'_':character).ToArray()).Trim().TrimEnd('.',' ');
        if(name.Length>100)
            name=name[..(char.IsHighSurrogate(name[99])?99:100)].TrimEnd('.',' ');
        if(name.Length==0)return fallback;
        return DeviceName.IsMatch(name.Split('.',2)[0].TrimEnd())?"_"+name:name;
    }

    private static string WithSequence(string stem,int sequence)=>sequence==1?stem:$"{stem} ({sequence})";

    private static void WriteNewFile(string directory,string stem,string markdown)
    {
        var temporary=Path.Combine(directory,$".lingnote-{Guid.NewGuid():N}.tmp");
        var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try
        {
            using(stream)
            using(var writer=new StreamWriter(stream))
                writer.Write(markdown);
            for(int sequence=1;;sequence++)
            {
                var target=Path.Combine(directory,WithSequence(stem,sequence)+".md");
                try
                {
                    File.Move(temporary,target);
                    return;
                }
                catch(IOException) when(File.Exists(target)||Directory.Exists(target))
                {
                    // Another export or an existing file owns this name.
                }
            }
        }
        finally
        {
            if(File.Exists(temporary))File.Delete(temporary);
        }
    }
}
