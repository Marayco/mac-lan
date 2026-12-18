namespace MacDow.Core;

// The hidden bar opens only when the pointer rests at the top edge. Brushing past the edge
// on the way to the Mac's own menu bar, or dragging something along it, leaves it tucked away.
public sealed class TabBarAutoHide(bool enabled=false)
{
    public const int RevealDelay=350,HideDelay=600;
    public bool Enabled{get;private set;}=enabled;
    public bool Revealed{get;private set;}=!enabled;
    // True while the pointer rests at the edge and the bar is about to open.
    public bool Arming=>!Revealed&&arrived!=null;
    long? departed,arrived;
    public void Configure(bool enabled){Enabled=enabled;Revealed=true;departed=arrived=null;}
    public bool Update(bool atEdge,bool insideBar,bool interacting,long now,bool pressing=false)
    {
        bool previous=Revealed;
        if(!Enabled||interacting||Revealed&&(atEdge||insideBar)){Revealed=true;departed=arrived=null;}
        else if(Revealed){departed??=now;if(now-departed.Value>=HideDelay){Revealed=false;departed=null;}}
        else if(atEdge&&!pressing){arrived??=now;if(now-arrived.Value>=RevealDelay){Revealed=true;arrived=null;}}
        else arrived=null;
        return previous!=Revealed;
    }
}
