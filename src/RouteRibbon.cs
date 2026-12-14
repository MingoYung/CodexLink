using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodexLink
{
    internal sealed class RouteRibbon : FrameworkElement
    {
        public static readonly DependencyProperty SecondsProperty = DependencyProperty.Register(
            "Seconds", typeof(double), typeof(RouteRibbon), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
        public double Seconds { get { return (double)GetValue(SecondsProperty); } set { SetValue(SecondsProperty,value); } }

        const double connectedRate = .30;
        const double cycleSeconds = 12;
        const double stopDuration = .48;
        double startTime, startPhase, startRate, targetRate, ramp = .60;
        double lastPhase = Double.NaN;
        readonly Stroke[] strokes, left, right;
        readonly RectangleGeometry leftClip = new RectangleGeometry(new Rect(0,0,300,76));
        readonly RectangleGeometry rightClip = new RectangleGeometry(new Rect(300,0,300,76));
        internal bool IsMoving { get { return targetRate > 0 || startRate > 0; } }
        internal event Action MotionSettled;

        // Fine stationary fibres share the same axis as the four moving strokes.
        // A single cached drawing keeps the background out of the animation clock.
        internal static Brush Field()
        {
            var drawing=new DrawingGroup();
            var glow=new RadialGradientBrush(Color.FromArgb(110,49,140,247),Colors.Transparent);
            var outer=Ink("#452A67ED","#846893FF","#856EECFF","#1510D7F9");
            var inner=Ink("#5068BDFF","#7094B3FF","#904BD5FC","#6E82FCFF");
            using(var dc=drawing.Open())
            {
                dc.DrawRectangle(Brushes.Transparent,null,new Rect(0,0,600,138));
                dc.DrawEllipse(glow,null,new Point(150,55),177,42);
                dc.DrawEllipse(glow,null,new Point(455,55),154,35);
                for(int lane=0;lane<2;lane++)
                {
                    var pen=new Pen(lane==0 ? outer:inner,.55);
                    for(int i=0;i<14;i++)
                    {
                        double t=i/13.0;
                        var g=new StreamGeometry();
                        using(var w=g.Open())
                        {
                            double sign=lane==0?1:-1;
                            double height=sign*(14+t*31);
                            double sweep=sign*(32-60*t);
                            w.BeginFigure(new Point(0,54+height),false,false);
                            w.BezierTo(new Point(42,54+sweep),new Point(65,54-height*.25),new Point(100,54),true,true);
                            w.BezierTo(new Point(168,54+height*.09),new Point(191+t*60,54-height),new Point(300,54),true,true);
                            w.BezierTo(new Point(370+t*37,54+height),new Point(432,54-sweep*.43),new Point(500,54),true,true);
                            w.BezierTo(new Point(538,54),new Point(575,54+sweep),new Point(600,54-height*.82),true,true);
                        }
                        dc.DrawGeometry(null,pen,g);
                    }
                }
                var dust=new SolidColorBrush(Color.FromArgb(106,168,214,255));
                var stars=new Random(174);
                for(int i=0;i<105;i++)
                {
                    double r=i%6==0?.92:.48;
                    dc.DrawEllipse(dust,null,new Point(stars.Next(6,593),stars.Next(3,110)),r,r);
                }
            }
            var brush=new DrawingBrush(drawing) { Stretch=Stretch.Fill, ViewboxUnits=BrushMappingMode.Absolute,
                Viewbox=new Rect(0,0,600,138) };
            RenderOptions.SetCachingHint(brush,CachingHint.Cache);
            brush.Freeze();
            return brush;
        }

        internal RouteRibbon()
        {
            // The original four Bézier guides are the resting pose. Pigment, pressure and visible extent differ by stroke.
            strokes = new[] {
                new Stroke("M98,34 C168,34 199,63 253,43 S363,0 409,28 S468,35 502,34",
                    from:0, to:.83, leftDepth:13, rightDepth:-12, turns:1, passes:3, initial:.70, tail:108,
                    widths:new[]{0,.95,1.75,.85,.5,1.25,.90,.42,0}, pigment:Ink("#208596BB","#C664A3FF","#CA35D6F8","#2273ABB3")),
                new Stroke("M98,34 C172,30 195,3 251,28 S341,66 401,42 S466,33 502,34",
                    from:.012, to:1, leftDepth:-9, rightDepth:12, turns:2, passes:4, initial:.75, tail:95,
                    widths:new[]{0,2.05,4.35,2.60,1.05,3.85,3.25,1.30,0}, pigment:Ink("#6E48BCF9","#D98CCBFF","#D27CDEFF","#6DB8DDDF")),
                new Stroke("M98,34 C170,34 195,14 254,32 S348,56 407,39 S464,34 502,34",
                    from:0, to:1, leftDepth:9, rightDepth:-14, turns:3, passes:5, initial:.32, tail:72,
                    widths:new[]{0,.95,2.65,1.40,.66,2.15,1.65,.78,0}, pigment:Ink("#888B90BE","#FF83A9FF","#FF52F7FF","#986CA7AD"), split:true),
                new Stroke("M98,36 C167,36 204,51 253,36 S361,15 406,31 S463,38 502,36",
                    from:.34, to:.97, leftDepth:-14, rightDepth:15, turns:4, passes:10, initial:.63, tail:37,
                    widths:new[]{0,.42,.97,.54,.29,1.16,.70,.33,0}, pigment:Ink("#119DA6C3","#EC94A8FF","#E876E3FD","#127CB2B3"))
            };
            left = (Stroke[])strokes.Clone(); right = (Stroke[])strokes.Clone();
            leftClip.Freeze(); rightClip.Freeze();
        }

        internal void SetMotion(bool connected, bool testing, bool visible)
        {
            double next = testing ? 1d : connected ? connectedRate : 0d;
            double now = Seconds;
            if (next != targetRate)
            {
                double progress = Math.Max(0,Math.Min(1,(now-startTime)/ramp));
                startPhase = PhaseAt(now);
                startRate += (targetRate-startRate)*progress*progress*(3-2*progress);
                startTime = now; targetRate = next;
                ramp = next == 0 ? stopDuration : testing ? .32 : .60;
            }
            if (!visible && targetRate == 0 && startRate > 0)
                HoldPose(now,PhaseAt(now));
        }

        // Integrate the eased velocity so a state change preserves both position and speed.
        double PhaseAt(double seconds)
        {
            double elapsed = Math.Max(0,seconds-startTime), t = Math.Min(elapsed,ramp), u = t/ramp;
            double blend = ramp*u*u*u*(1-.5*u);
            return startPhase + startRate*t + (targetRate-startRate)*blend + targetRate*(elapsed-t);
        }

        void HoldPose(double seconds,double phase)
        {
            startTime = seconds; startPhase = phase; startRate = 0;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double now = Seconds, phase = PhaseAt(now) % cycleSeconds;
            if (phase != lastPhase)
            {
                foreach (var stroke in strokes) stroke.Prepare(phase);
                Array.Sort(left,(a,b) => a.LeftDepth.CompareTo(b.LeftDepth));
                Array.Sort(right,(a,b) => a.RightDepth.CompareTo(b.RightDepth));
                lastPhase = phase;
            }
            DrawHalf(dc,leftClip,left);
            DrawHalf(dc,rightClip,right);
            if (targetRate == 0 && startRate > 0 && now >= startTime+ramp)
            {
                HoldPose(now,phase);
                var finished = MotionSettled;
                if (finished != null) Dispatcher.BeginInvoke(DispatcherPriority.Background,finished);
            }
        }

        static void DrawHalf(DrawingContext dc, Geometry clip, Stroke[] layers)
        {
            dc.PushClip(clip);
            foreach (var stroke in layers) dc.DrawDrawing(stroke.Drawing);
            dc.Pop();
        }

        static GradientStop Stop(double at, string color)
        {
            return new GradientStop((Color)ColorConverter.ConvertFromString(color),at);
        }

        static LinearGradientBrush Ink(string tail,string leftPool,string rightPool,string tip)
        {
            var brush = new LinearGradientBrush { StartPoint=new Point(0,0), EndPoint=new Point(1,0) };
            brush.GradientStops.Add(Stop(0,tail)); brush.GradientStops.Add(Stop(.23,leftPool));
            brush.GradientStops.Add(Stop(.69,rightPool)); brush.GradientStops.Add(Stop(1,tip));
            brush.Freeze();
            return brush;
        }

        sealed class Stroke
        {
            const int segments = 48;
            const double axis = 34;
            struct Sample { internal double X, Height, Depth, Radius; }
            readonly Sample[] guide = new Sample[segments+1];
            readonly double[] y = new double[segments+1], radius = new double[segments+1];
            readonly int turns, passes, leftIndex, rightIndex;
            readonly double initial, tail;
            readonly TranslateTransform travel = new TranslateTransform();
            readonly StreamGeometry body = new StreamGeometry();
            readonly StreamGeometry dryEdge;
            internal readonly DrawingGroup Drawing = new DrawingGroup();
            internal double LeftDepth, RightDepth;

            internal Stroke(string path,double from,double to,double leftDepth,double rightDepth,int turns,int passes,
                double initial,double tail,double[] widths,Brush pigment,bool split=false)
            {
                this.turns=turns; this.passes=passes; this.initial=initial; this.tail=tail;
                var curve = Geometry.Parse(path).GetFlattenedPathGeometry(.035,ToleranceType.Absolute);
                for (int i=0;i<=segments;i++)
                {
                    double v=(double)i/segments;
                    Point point,tangent;
                    curve.GetPointAtFractionLength(from+(to-from)*v,out point,out tangent);
                    double u=(point.X-98)/404, lobe=Math.Sin(Math.PI*(u<.5 ? 2*u : 2*u-1));
                    double step=v*(widths.Length-1);
                    int j=Math.Min((int)step,widths.Length-2);
                    double mix=step-j;
                    guide[i]=new Sample { X=point.X, Height=point.Y-axis,
                        Depth=(u<.5 ? leftDepth : rightDepth)*lobe,
                        Radius=.5*(widths[j]+(widths[j+1]-widths[j])*mix) };
                }
                leftIndex=Nearest(199); rightIndex=Nearest(401);
                var bleed=pigment.Clone(); bleed.Opacity=.20; bleed.Freeze();
                var rim=new Pen(bleed,.80) { LineJoin=PenLineJoin.Round }; rim.Freeze();
                Drawing.Children.Add(new GeometryDrawing(pigment,rim,body));
                if (split)
                {
                    var fleck=new LinearGradientBrush { StartPoint=new Point(0,0),EndPoint=new Point(1,0) };
                    fleck.GradientStops.Add(Stop(.08,"#00F6FFFF")); fleck.GradientStops.Add(Stop(.22,"#B6F6FFFF"));
                    fleck.GradientStops.Add(Stop(.36,"#00F6FFFF")); fleck.GradientStops.Add(Stop(.51,"#00F6FFFF"));
                    fleck.GradientStops.Add(Stop(.66,"#A1F6FFFF")); fleck.GradientStops.Add(Stop(.80,"#00F6FFFF"));
                    fleck.Freeze(); dryEdge=new StreamGeometry();
                    Drawing.Children.Add(new GeometryDrawing(fleck,null,dryEdge));
                }
                var glow=new LinearGradientBrush { MappingMode=BrushMappingMode.Absolute,
                    StartPoint=new Point(0,0),EndPoint=new Point(tail*1.18,0),Transform=travel };
                glow.GradientStops.Add(Stop(0,"#0098C6D0")); glow.GradientStops.Add(Stop(.20,"#427BABB9"));
                glow.GradientStops.Add(Stop(.48,"#919ED5DD")); glow.GradientStops.Add(Stop(.68,"#E9DCF9F9"));
                glow.GradientStops.Add(Stop(.80,"#FFFFFEFA")); glow.GradientStops.Add(Stop(.864,"#ECF0FFFF"));
                glow.GradientStops.Add(Stop(.926,"#676F9EAB")); glow.GradientStops.Add(Stop(1,"#00739DA7"));
                var halo=glow.Clone(); halo.Transform=travel; halo.Opacity=.29;
                Drawing.Children.Add(new GeometryDrawing(glow,new Pen(halo,1.0),body));
            }

            int Nearest(double x)
            {
                int best=0;
                for(int i=1;i<=segments;i++) if(Math.Abs(guide[i].X-x)<Math.Abs(guide[best].X-x)) best=i;
                return best;
            }

            static double Smooth(double x)
            {
                x=Math.Max(0,Math.Min(1,x)); return x*x*(3-2*x);
            }

            internal void Prepare(double phase)
            {
                double angle=phase*turns*2*Math.PI/cycleSeconds, cos=Math.Cos(angle), sin=Math.Sin(angle);
                double lap=initial+phase*passes/cycleSeconds;
                double start=guide[0].X, end=guide[segments].X;
                // Wrap only after the whole tail has left, and re-enter ahead of the first visible point.
                double head=start-.18*tail+(lap-Math.Floor(lap))*(end-start+1.18*tail);
                travel.X=head-tail;
                for(int i=0;i<=segments;i++)
                {
                    Sample p=guide[i];
                    y[i]=axis+p.Height*cos+p.Depth*sin;
                    double d=(p.X-head)/tail;
                    double wake=Smooth((d+1)/.87)*Smooth((.16-d)/.22);
                    radius[i]=p.Radius+Math.Min(.78*p.Radius,1.16)*wake;
                }
                Outline(body,-1,1);
                if(dryEdge!=null) Outline(dryEdge,-.74,-.36);
                LeftDepth=guide[leftIndex].Depth*cos-guide[leftIndex].Height*sin;
                RightDepth=guide[rightIndex].Depth*cos-guide[rightIndex].Height*sin;
            }

            Point Edge(int i,double side) { return new Point(guide[i].X,y[i]+side*radius[i]); }

            // Midpoint quadratics give both edges continuous tangents, including the tapered ends.
            void Outline(StreamGeometry shape,double top,double bottom)
            {
                using(var pen=shape.Open())
                {
                    pen.BeginFigure(Edge(0,top),true,true);
                    DrawEdge(pen,top,0,1);
                    pen.LineTo(Edge(segments,bottom),true,false);
                    DrawEdge(pen,bottom,segments,-1);
                }
            }

            void DrawEdge(StreamGeometryContext pen,double side,int first,int direction)
            {
                for(int j=1;j<segments;j++)
                {
                    int i=first+j*direction;
                    Point a=Edge(i,side),b=Edge(i+direction,side);
                    pen.QuadraticBezierTo(a,new Point((a.X+b.X)/2,(a.Y+b.Y)/2),true,false);
                }
                pen.LineTo(Edge(first+segments*direction,side),true,false);
            }
        }
    }
}
