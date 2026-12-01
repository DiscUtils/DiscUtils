//
// Copyright (c) 2008-2011, Kenneth Bell
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.
//

using LTRData.Extensions.Buffers;

namespace DiscUtils.Ntfs;

internal readonly struct DirectoryEntry
{
    internal Directory ParentDirectory { get; }

    public DirectoryEntry(Directory directory, FileRecordReference fileReference, FileNameRecord fileDetails)
    {
        ParentDirectory = directory;
        Reference = fileReference;
        Details = fileDetails;
    }

    public FileNameRecord Details { get; }

    public bool IsDirectory => (Details.Flags & NtfsFileAttributes.Directory) != 0;

    public FileRecordReference Reference { get; }

    public string SearchName
    {
        get
        {
            var fileName = Details.FileName;
            if (!fileName.Contains('.'))
            {
                return $"{fileName}.";
            }

            return fileName;
        }
    }

    internal void UpdateFrom(File file)
    {
        file.FreshenFileName(Details, true);
        ParentDirectory.UpdateEntry(this);
    }
}