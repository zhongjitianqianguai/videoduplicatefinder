// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;

namespace VDF.GUI.Data {
	// The list box uses an indexed IList. Keep recent messages in memory and
	// allow older pages to be scrolled, copied and exported from the same list.
	public sealed class SessionLog : IList, INotifyCollectionChanged, INotifyPropertyChanged, IDisposable {
		const int PageSize = 1024;
		readonly List<(long Offset, string[]? Fallback)> pages = [];
		readonly List<string> tail = new(PageSize);
		FileStream? spool;
		string[]? page;
		int pageIndex = -1;
		public int Count => pages.Count * PageSize + tail.Count;
		public event NotifyCollectionChangedEventHandler? CollectionChanged;
		public event PropertyChangedEventHandler? PropertyChanged;

		void FlushPage() {
			long offset = -1;
			try {
				spool ??= new FileStream(Path.Combine(Path.GetTempPath(), $"vdf-log-{Guid.NewGuid():N}"),
					FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
				offset = spool.Seek(0, SeekOrigin.End);
				using var writer = new BinaryWriter(spool, Encoding.UTF8, leaveOpen: true);
				foreach (var line in tail) writer.Write(line);
				writer.Flush();
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { offset = -1; }
			pages.Add((offset, offset < 0 ? tail.ToArray() : null));
			tail.Clear();
		}

		public string this[int index] {
			get {
				if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
				int number = index / PageSize;
				if (number == pages.Count) return tail[index % PageSize];
				if (number != pageIndex) {
					var (offset, fallback) = pages[number];
					if (fallback != null) page = fallback;
					else {
						spool!.Position = offset;
						using var reader = new BinaryReader(spool, Encoding.UTF8, leaveOpen: true);
						var data = new string[PageSize];
						for (int i = 0; i < data.Length; i++) data[i] = reader.ReadString();
						page = data;
					}
					pageIndex = number;
				}
				return page![index % PageSize];
			}
		}

		public void Add(string message) {
			if (tail.Count == PageSize) FlushPage();
			tail.Add(message);
			Notify(new(NotifyCollectionChangedAction.Add, message, Count - 1));
		}
		void Notify(NotifyCollectionChangedEventArgs args) {
			PropertyChanged?.Invoke(this, new(nameof(Count)));
			PropertyChanged?.Invoke(this, new("Item[]"));
			CollectionChanged?.Invoke(this, args);
		}
		public void Clear() {
			Dispose();
			Notify(new(NotifyCollectionChangedAction.Reset));
		}
		public void Dispose() {
			tail.Clear();
			pages.Clear();
			pageIndex = -1;
			page = null;
			spool?.Dispose();
			spool = null;
		}
		public IEnumerator GetEnumerator() {
			for (int i = 0; i < Count; i++) yield return this[i];
		}
		int IList.IndexOf(object? value) {
			for (int i = 0; i < Count; i++) if (Equals(value, this[i])) return i;
			return -1;
		}
		bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
		void ICollection.CopyTo(Array array, int index) {
			foreach (string line in this) array.SetValue(line, index++);
		}
		bool IList.IsReadOnly => true;
		bool IList.IsFixedSize => false;
		bool ICollection.IsSynchronized => false;
		object ICollection.SyncRoot => this;
		object? IList.this[int i] { get => this[i]; set => throw new NotSupportedException(); }
		int IList.Add(object? value) => throw new NotSupportedException();
		void IList.Insert(int index, object? value) => throw new NotSupportedException();
		void IList.Remove(object? value) => throw new NotSupportedException();
		void IList.RemoveAt(int index) => throw new NotSupportedException();
	}
}
