import guitarpro as gp, sys
def make(version, path):
    s = gp.Song()
    s.title='Fixture'; s.artist='Tester'; s.album='Alb'; s.tempo=120
    s.measureHeaders=[]
    s.tracks=[]
    for i in range(5):
        h = gp.MeasureHeader(); 
        h.number=i+1
        h.timeSignature = gp.TimeSignature(numerator=4 if i!=3 else 3, denominator=gp.Duration(4))
        if i==0:
            h.marker = gp.Marker(title='Intro'); h.isRepeatOpen=True
        if i==2: h.repeatClose=1
        if i==4: h.marker = gp.Marker(title='Outro')
        s.addMeasureHeader(h)
    t = gp.Track(s); t.name='Guitar'
    t.strings=[gp.GuitarString(n+1,v) for n,v in enumerate([64,59,55,50,45,40])]
    s.tracks.append(t)
    for mi,m in enumerate(t.measures):
        v=m.voices[0]
        n = 4 if mi!=3 else 3
        for b in range(n):
            beat=gp.Beat(v); beat.start=m.start+b*960
            beat.duration=gp.Duration(4); beat.status=gp.BeatStatus.normal
            note=gp.Note(beat); note.string=1+(b%6); note.value=b+mi; note.velocity=95
            if mi==1 and b==1:
                note.effect.hammer=True
                note.effect.palmMute=True
            beat.notes.append(note)
            if mi==1 and b==2:
                mt=gp.MixTableChange(); mt.tempo=gp.MixTableItem(90, 0); beat.effect.mixTableChange=mt
            v.beats.append(beat)
    gp.write(s, path, version=version)
make((5,1,0),'fx51.gp5'); make((5,0,0),'fx50.gp5')
# sanity roundtrip
s=gp.parse('fx51.gp5'); print(len(s.measureHeaders), [h.repeatClose for h in s.measureHeaders], s.tracks[0].measures[1].voices[0].beats[2].effect.mixTableChange.tempo.value)
