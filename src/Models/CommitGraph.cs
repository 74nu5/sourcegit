using System;
using System.Collections.Generic;

using Avalonia;
using Avalonia.Media;

namespace SourceGit.Models
{
    public record CommitGraphLayout(double StartX, double StartY, double ClipWidth, double RowHeight);

    public enum GraphLaneMode
    {
        /// <summary>
        ///     A path sits at the rank it happens to hold among the live paths, so it drifts
        ///     left whenever a path on its left ends. This is the historical behaviour.
        /// </summary>
        Compact = 0,

        /// <summary>
        ///     A path keeps the lane it was given when it was created until it ends, so a
        ///     branch never changes column while it is alive.
        /// </summary>
        Stable,
    }

    public enum CommitGraphHighlighting
    {
        All = 0,
        CurrentBranchOnly,
        SelectedCommitsOnly,
        CurrentBranchAndSelectedCommits,
        SelectedCommitsOnlyFirstParent,
    }

    public partial class CommitGraph
    {
        public static void SetDefaultPens(double thickness = 2)
        {
            SetPens(s_defaultPenColors, thickness);
        }

        public static void SetPens(List<Color> colors, double thickness)
        {
            var pens = new Pen[colors.Count];
            for (var i = 0; i < colors.Count; i++)
                pens[i] = new Pen(colors[i].ToUInt32(), thickness);

            s_pens = pens;
            s_penCount = colors.Count;
        }

        public static Pen GetPen(int color)
        {
            var pens = s_pens;
            if (pens.Length == 0)
                return s_fallbackPen;

            return pens[(uint)color < (uint)pens.Length ? color : 0];
        }

        public class Path(int color, bool isHighlighted)
        {
            public List<Point> Points { get; } = [];
            public int Color { get; } = color;
            public bool IsHighlighted { get; } = isHighlighted;
        }

        public class Link
        {
            public Point Start;
            public Point Control;
            public Point End;
            public int Color;
            public bool IsHighlighted;
        }

        public enum DotType
        {
            Default,
            Head,
            Merge,
            Stash,
            Uncommitted,
        }

        public class Dot
        {
            public DotType Type;
            public Point Center;
            public int Color;
            public bool IsHighlighted;
        }

        public List<Path> Paths { get; } = [];
        public List<Link> Links { get; } = [];
        public List<Dot> Dots { get; } = [];

        /// <summary>
        ///     Horizontal room the curves need, in pixels.
        /// </summary>
        public double Width { get; private set; } = 0;

        /// <summary>
        ///     Number of paths that had to share the last lane because the lane budget was
        ///     exhausted. Always 0 in <see cref="GraphLaneMode.Compact"/>.
        /// </summary>
        public int HiddenLanes { get; private set; } = 0;

        public static CommitGraph Generate(List<Commit> commits, bool firstParentOnlyEnabled, CommitGraphHighlighting highlighting, HashSet<string> highlightExtraCommits, GraphLaneMode laneMode = GraphLaneMode.Compact, string pinnedHead = null)
        {
            const double unitWidth = 12;
            const double halfWidth = 6;
            const double unitHeight = 1;
            const double halfHeight = 0.5;

            var temp = new CommitGraph();
            var unsolved = new List<PathHelper>();
            var ended = new List<PathHelper>();
            var offsetY = -halfHeight;
            var colorPicker = new ColorPicker();
            var defHighlighting = highlighting == CommitGraphHighlighting.All;

            // Reserving lane 0 only makes sense when the branch it is held for is actually
            // part of the window, otherwise the leftmost lane would stay empty.
            LaneAllocator laneAllocator = null;
            string laneAnchor = null;
            if (laneMode == GraphLaneMode.Stable)
            {
                laneAnchor = ResolveLaneAnchor(commits, pinnedHead);
                laneAllocator = new LaneAllocator(laneAnchor != null);
            }

            // Compact holds no lane identity, so a pin here can mean one thing only: the
            // leftmost column. It is resolved from the pin alone and never from what is
            // checked out -- the fallback that serves Stable would move the default layout,
            // which has to stay exactly what it was.
            var compactPin = laneMode == GraphLaneMode.Compact ? ResolveCompactPin(commits, pinnedHead) : null;
            PathHelper leftmostHolder = null;

            var rowIndex = -1;

            // Horizontal position of a lane, matching the compact layout for the same rank.
            static double LaneX(int lane) => 4 - halfWidth + (lane + 1) * unitWidth;

            foreach (var commit in commits)
            {
                PathHelper major = null;
                rowIndex++;

                // Update current y offset
                offsetY += unitHeight;

                // Which path holds the leftmost column on this row, settled before the walk
                // rather than after it: the row where a pin first applies is then laid out in
                // one pass, instead of starting on the right and swinging left on the next.
                var holder = leftmostHolder;
                var holds = holder != null;
                if (compactPin != null && holder == null && commit.SHA.Equals(compactPin, StringComparison.Ordinal))
                {
                    // Find returns the same path the walk below will pick as major, so a
                    // commit several paths converge on cannot pin one and continue another.
                    holder = unsolved.Find(x => x.Next.Equals(commit.SHA, StringComparison.Ordinal));
                    holds = true;
                }

                leftmostHolder = holder;

                // Find first curves that links to this commit and marks others that links to this commit ended.
                var offsetX = 4 - halfWidth + (holds ? unitWidth : 0);

                // Slots stop being handed out in list order once one is held, so the widest
                // is no longer simply the last.
                var maxOffsetOld = unsolved.Count > 0
                    ? (holds ? WidestLastX(unsolved) : unsolved[^1].LastX)
                    : offsetX + unitWidth;
                var isHighlighted = defHighlighting;

                // The held path takes the commit it reaches, whatever its rank in the list.
                // Left to the walk below, a branch merging in could be found first, become
                // the row's major, and the held path would end into it -- handing the
                // leftmost column away in the middle of the very trunk it was pinned to.
                if (holder != null && holder.Next.Equals(commit.SHA, StringComparison.Ordinal))
                {
                    major = holder;
                    isHighlighted = major.IsHighlighted;

                    if (commit.Parents.Count > 0)
                    {
                        major.Next = commit.Parents[0];
                        major.Goto(LaneX(0), offsetY, halfHeight);
                    }
                    else
                    {
                        major.End(LaneX(0), offsetY, halfHeight);
                        ended.Add(major);
                    }
                }

                foreach (var l in unsolved)
                {
                    if (ReferenceEquals(l, holder))
                    {
                        // Placed just above when it reaches this commit; otherwise it simply
                        // keeps its column. Either way it takes no slot from the walk.
                        if (!ReferenceEquals(major, holder))
                            l.Pass(LaneX(0), offsetY, halfHeight);

                        continue;
                    }

                    if (l.Next.Equals(commit.SHA, StringComparison.Ordinal))
                    {
                        if (major == null)
                        {
                            offsetX += unitWidth;
                            major = l;
                            isHighlighted = major.IsHighlighted;

                            var majorX = laneAllocator != null ? LaneX(l.Lane) : offsetX;
                            if (commit.Parents.Count > 0)
                            {
                                major.Next = commit.Parents[0];
                                major.Goto(majorX, offsetY, halfHeight);
                            }
                            else
                            {
                                major.End(majorX, offsetY, halfHeight);
                                ended.Add(l);
                            }
                        }
                        else
                        {
                            l.End(major.LastX, offsetY, halfHeight);
                            ended.Add(l);

                            if (!isHighlighted && l.IsHighlighted)
                                isHighlighted = true;
                        }
                    }
                    else
                    {
                        offsetX += unitWidth;
                        l.Pass(laneAllocator != null ? LaneX(l.Lane) : offsetX, offsetY, halfHeight);
                    }
                }

                // Remove ended curves from unsolved
                foreach (var l in ended)
                {
                    colorPicker.Recycle(l.Path.Color);
                    laneAllocator?.Release(l.Lane, rowIndex);

                    if (ReferenceEquals(l, leftmostHolder))
                        leftmostHolder = null;

                    unsolved.Remove(l);
                }
                ended.Clear();

                // Calculate highlighted state
                if (!isHighlighted)
                {
                    switch (highlighting)
                    {
                        case CommitGraphHighlighting.CurrentBranchOnly:
                            isHighlighted = commit.IsMerged;
                            break;
                        case CommitGraphHighlighting.SelectedCommitsOnly:
                        case CommitGraphHighlighting.SelectedCommitsOnlyFirstParent:
                            if (highlightExtraCommits.Remove(commit.SHA))
                            {
                                isHighlighted = true;
                                // Highlight first parent, other parents are dealt with later
                                if (commit.Parents.Count > 0)
                                    highlightExtraCommits.Add(commit.Parents[0]);
                            }
                            break;
                        default: // CommitGraphHighlighting.CurrentBranchAndSelectedCommits
                            if (commit.IsMerged)
                            {
                                isHighlighted = true;
                            }
                            else if (highlightExtraCommits.Remove(commit.SHA))
                            {
                                isHighlighted = true;
                                // Highlight first parent, other parents are dealt with later
                                if (commit.Parents.Count > 0)
                                    highlightExtraCommits.Add(commit.Parents[0]);
                            }
                            break;
                    }
                }
                commit.IsHighlightedInGraph = isHighlighted;

                // If no path found, create new curve for branch head
                // Otherwise, create new curve for new merged commit
                if (major == null)
                {
                    // holds without a holder means the pin lands on a commit no live path
                    // reaches: the path is born here, and it is born in the held column.
                    var isHolder = holds && holder == null;
                    if (!isHolder)
                        offsetX += unitWidth;

                    if (commit.Parents.Count > 0)
                    {
                        var lane = laneAllocator?.Acquire(rowIndex, commit.SHA.Equals(laneAnchor, StringComparison.Ordinal)) ?? 0;
                        var startX = laneAllocator != null ? LaneX(lane) : (isHolder ? LaneX(0) : offsetX);
                        major = new PathHelper(commit.Parents[0], isHighlighted, colorPicker.Next(), new Point(startX, offsetY)) { Lane = lane };
                        unsolved.Add(major);
                        temp.Paths.Add(major.Path);

                        if (isHolder)
                            leftmostHolder = major;
                    }
                }
                else if (isHighlighted && !major.IsHighlighted && commit.Parents.Count > 0)
                {
                    major.Highlight();
                    temp.Paths.Add(major.Path);
                }

                // Calculate link position of this commit.
                var position = new Point(major?.LastX ?? offsetX, offsetY);
                var dotColor = major?.Path.Color ?? 0;
                var anchor = new Dot() { Center = position, Color = dotColor, IsHighlighted = isHighlighted };
                if (commit.IsUncommitted)
                    anchor.Type = DotType.Uncommitted;
                else if (commit.IsStash)
                    anchor.Type = DotType.Stash;
                else if (commit.IsCurrentHead)
                    anchor.Type = DotType.Head;
                else if (commit.Parents.Count > 1)
                    anchor.Type = DotType.Merge;
                else
                    anchor.Type = DotType.Default;
                temp.Dots.Add(anchor);

                // Deal with other parents (the first parent has been processed)
                if (!firstParentOnlyEnabled)
                {
                    if (highlighting == CommitGraphHighlighting.SelectedCommitsOnlyFirstParent)
                        isHighlighted = false;

                    for (int j = 1; j < commit.Parents.Count; j++)
                    {
                        var parentHash = commit.Parents[j];
                        var parent = unsolved.Find(x => x.Next.Equals(parentHash, StringComparison.Ordinal));
                        if (parent != null)
                        {
                            if (isHighlighted && !parent.IsHighlighted)
                            {
                                parent.Goto(parent.LastX, offsetY + halfHeight, halfHeight);
                                parent.Highlight();
                                temp.Paths.Add(parent.Path);
                            }

                            temp.Links.Add(new Link
                            {
                                Start = position,
                                End = new Point(parent.LastX, offsetY + halfHeight),
                                Control = new Point(parent.LastX, position.Y),
                                Color = parent.Path.Color,
                                IsHighlighted = isHighlighted,
                            });
                        }
                        else
                        {
                            offsetX += unitWidth;

                            var lane = laneAllocator?.Acquire(rowIndex, false) ?? 0;
                            var laneX = laneAllocator != null ? LaneX(lane) : offsetX;

                            // Create new curve for parent commit that not includes before
                            var l = new PathHelper(parentHash, isHighlighted, colorPicker.Next(), position, new Point(laneX, position.Y + halfHeight)) { Lane = lane };
                            unsolved.Add(l);
                            temp.Paths.Add(l.Path);
                        }
                    }
                }

                // Margins & colors (used by Views.Histories).
                commit.Color = dotColor;
                commit.LeftMargin = laneAllocator != null
                    ? LaneX(laneAllocator.MaxLane) + halfWidth + 2
                    : Math.Max(offsetX, maxOffsetOld) + halfWidth + 2;

                if (commit.LeftMargin > temp.Width)
                    temp.Width = commit.LeftMargin;
            }

            // Deal with curves haven't ended yet.
            for (var i = 0; i < unsolved.Count; i++)
            {
                var path = unsolved[i];
                var endY = (commits.Count - 0.5) * unitHeight;

                if (path.Path.Points.Count == 1 && Math.Abs(path.Path.Points[0].Y - endY) < 0.0001)
                    continue;

                path.End(laneAllocator != null ? LaneX(path.Lane) : (i + 0.5) * unitWidth + 4, endY + halfHeight, halfHeight);
            }
            unsolved.Clear();

            if (laneAllocator != null)
            {
                temp.HiddenLanes = laneAllocator.Overflow;

                // Every row shares the same margin in stable mode, and the last rows may have
                // been laid out before the widest lane was reached.
                var width = LaneX(laneAllocator.MaxLane) + halfWidth + 2;
                foreach (var commit in commits)
                    commit.LeftMargin = width;
                temp.Width = width;
            }

            return temp;
        }

        private class ColorPicker
        {
            public int Next()
            {
                if (_colorsQueue.Count == 0)
                {
                    for (var i = 0; i < s_penCount; i++)
                        _colorsQueue.Enqueue(i);
                }

                return _colorsQueue.Dequeue();
            }

            public void Recycle(int idx)
            {
                if (!_colorsQueue.Contains(idx))
                    _colorsQueue.Enqueue(idx);
            }

            private Queue<int> _colorsQueue = new Queue<int>();
        }

        private class PathHelper
        {
            public Path Path { get; private set; }
            public string Next { get; set; }
            public double LastX { get; private set; }
            public int Lane { get; set; } = 0;
            public bool IsHighlighted { get => Path.IsHighlighted; }

            public PathHelper(string next, bool IsHighlighted, int color, Point start)
            {
                Next = next;
                LastX = start.X;
                _lastY = start.Y;

                Path = new Path(color, IsHighlighted);
                Path.Points.Add(start);
            }

            public PathHelper(string next, bool IsHighlighted, int color, Point start, Point to)
            {
                Next = next;
                LastX = to.X;
                _lastY = to.Y;

                Path = new Path(color, IsHighlighted);
                Path.Points.Add(start);
                Path.Points.Add(to);
            }

            /// <summary>
            ///     A path that just passed this row.
            /// </summary>
            /// <param name="x"></param>
            /// <param name="y"></param>
            /// <param name="halfHeight"></param>
            public void Pass(double x, double y, double halfHeight)
            {
                if (x > LastX)
                {
                    Add(LastX, _lastY);
                    Add(x, y - halfHeight);
                }
                else if (x < LastX)
                {
                    Add(LastX, y - halfHeight);
                    y += halfHeight;
                    Add(x, y);
                }

                LastX = x;
                _lastY = y;
            }

            /// <summary>
            ///     A path that has commit in this row but not ended
            /// </summary>
            /// <param name="x"></param>
            /// <param name="y"></param>
            /// <param name="halfHeight"></param>
            public void Goto(double x, double y, double halfHeight)
            {
                if (x > LastX)
                {
                    Add(LastX, _lastY);
                    Add(x, y - halfHeight);
                }
                else if (x < LastX)
                {
                    var minY = y - halfHeight;
                    if (minY > _lastY)
                        minY -= halfHeight;

                    Add(LastX, minY);
                    Add(x, y);
                }

                LastX = x;
                _lastY = y;
            }

            /// <summary>
            ///     A path that has commit in this row and end.
            /// </summary>
            /// <param name="x"></param>
            /// <param name="y"></param>
            /// <param name="halfHeight"></param>
            public void End(double x, double y, double halfHeight)
            {
                if (x > LastX)
                {
                    Add(LastX, _lastY);
                    Add(x, y - halfHeight);
                }
                else if (x < LastX)
                {
                    Add(LastX, y - halfHeight);
                }

                Add(x, y);

                LastX = x;
                _lastY = y;
            }

            /// <summary>
            ///     End the current path and create a new highlighted from the end.
            /// </summary>
            public void Highlight()
            {
                var color = Path.Color;
                Add(LastX, _lastY);

                Path = new Path(color, true);
                Path.Points.Add(new Point(LastX, _lastY));
                _endY = 0;
            }

            private void Add(double x, double y)
            {
                if (_endY < y)
                {
                    Path.Points.Add(new Point(x, y));
                    _endY = y;
                }
            }

            private double _lastY = 0;
            private double _endY = 0;
        }

        private static int s_penCount = 0;
        private static Pen[] s_pens = [];
        private static readonly Pen s_fallbackPen = new Pen(Brushes.Gray, 2);
        private static readonly List<Color> s_defaultPenColors = [
            Colors.Orange,
            Colors.ForestGreen,
            Colors.Turquoise,
            Colors.Olive,
            Colors.Magenta,
            Colors.Red,
            Colors.Khaki,
            Colors.Lime,
            Colors.RoyalBlue,
            Colors.Teal,
        ];
    }
}
