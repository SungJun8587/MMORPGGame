using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Text.Json;
namespace Game.Tool;
internal sealed class WaterAlphaReviewDialog : Form
{
    const int Threshold=32;
    readonly TextBox log=new(){Multiline=true,ReadOnly=true,Dock=DockStyle.Fill,ScrollBars=ScrollBars.Both};
    readonly Button run=new(){Text="Compare isolated RGBA water capture with R8 mask PNG",Dock=DockStyle.Top,Height=48};
    bool busy;
    public WaterAlphaReviewDialog()
    {
        Text="GPU Water - offline visual review"; Width=900; Height=600;
        var edit=new Button{Text="Edit R8 water mask (offline)",Dock=DockStyle.Top,Height=40};
        edit.Click+=(_,_)=>{if(busy)return;try{using var d=new WaterMaskEditor();d.ShowDialog(this);}catch(Exception ex){MessageBox.Show(this,ex.Message);}};
        Controls.Add(log);Controls.Add(run);Controls.Add(edit);StudioTheme.Apply(this);
        log.Text="Use an isolated transparent water pass, not a composited screenshot. Mask PNG must be grayscale, with raw R8 values (bit 16 = water), top-left origin, covering the same world rectangle. No collision changes.";
        run.Click+=async (_,_)=>await Execute();
        FormClosing+=(_,e)=>{if(busy)e.Cancel=true;};
    }
    async Task Execute()
    {
        using var a=new OpenFileDialog{Filter="PNG|*.png",Title="Select isolated RGBA water capture"};
        if(a.ShowDialog(this)!=DialogResult.OK)return;
        using var m=new OpenFileDialog{Filter="PNG|*.png",Title="Select raw R8 mask PNG"};
        if(m.ShowDialog(this)!=DialogResult.OK)return;
        busy=true;run.Enabled=false;
        try {
            string report=await Task.Run(()=>Analyze(a.FileName,m.FileName));
            log.Text=report;
            using var save=new SaveFileDialog{Filter="JSON|*.json",FileName="water.review.json"};
            if(save.ShowDialog(this)==DialogResult.OK)
            {
                using var stream=new FileStream(save.FileName,FileMode.CreateNew);
                using var writer=new StreamWriter(stream);writer.Write(report);
            }
        } catch(Exception ex){log.AppendText(Environment.NewLine+"FAILED: "+ex.Message);}
        finally{busy=false;run.Enabled=true;}
    }
    static string Analyze(string capture,string mask)
    {
        using var image=new Bitmap(capture);using var grid=new Bitmap(mask);
        if((long)image.Width*image.Height>16000000||(long)grid.Width*grid.Height>2000000)
            throw new InvalidDataException("Image exceeds review limit.");
        if(!Image.IsAlphaPixelFormat(image.PixelFormat))
            throw new InvalidDataException("Capture must have an alpha channel.");
        var wet=new bool[grid.Width*grid.Height];
        for(int y=0;y<grid.Height;y++)for(int x=0;x<grid.Width;x++)
        {
            var c=grid.GetPixel(x,y);
            if(c.R!=c.G||c.R!=c.B||c.A!=255||c.R>31)throw new InvalidDataException("Mask is not raw grayscale R8 flags.");
            wet[y*grid.Width+x]=(c.R&16)!=0;
        }
        long visibleWet=0,visibleDry=0,lowWet=0,lowDry=0;
        for(int y=0;y<image.Height;y++)for(int x=0;x<image.Width;x++)
        {
            int gx=(int)(((2L*x+1)*grid.Width)/(2L*image.Width));
            int gy=(int)(((2L*y+1)*grid.Height)/(2L*image.Height));
            bool w=wet[gy*grid.Width+gx], visible=image.GetPixel(x,y).A>=Threshold;
            if(w){if(visible)visibleWet++;else lowWet++;}
            else{if(visible)visibleDry++;else lowDry++;}
        }
        return JsonSerializer.Serialize(new { Capture=capture,Mask=mask,Threshold, image.Width,image.Height,
            MaskWidth=grid.Width,MaskHeight=grid.Height,VisibleWet=visibleWet,VisibleDry=visibleDry,
            LowAlphaWet=lowWet,LowAlphaDry=lowDry,Status=visibleDry>0?"ReviewRequired":visibleWet==0?"Inconclusive":"NoDryPixelLeakDetected",
            RuntimeVerified=false,CollisionVerified=false,AlignmentVerified=false,
            Note="Offline visual comparison only. Low alpha on wet cells may be intentional. Input alignment must be verified manually."},
            new JsonSerializerOptions{WriteIndented=true});
    }
}
