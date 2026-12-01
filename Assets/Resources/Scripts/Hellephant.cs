using UnityEngine;
using System.Collections.Generic;

public class Hellephant : MonoBehaviour, IGameRuleActor {
    public bool Active = true;
    public float speed = 2f;
    public float health = 300f;
    public float damage = 0.3f;
    public float moving = 0f;
    public Dictionary<string, object> propertyList = new Dictionary<string, object> {
        { nameof(speed), 2f },
        { nameof(health), 300f },
        { nameof(damage), 0.3f },
        { nameof(moving), 0f },
    };
    private Dictionary<string, float> timers = new Dictionary<string, float>();
    public void EvalFixedUpdate(){
        {
            Action.Edit("this.moving","1",scopeList);
            Action.NavigateTo("this.speed","Player.x","Player.y","Player.z",gameObject,scopeList);
        }
        if(Condition.Compare("Player.health<0",scopeList)){
            Action.Edit("this.moving","0",scopeList);
            Action.Edit("this.speed","0",scopeList);
        }
        if(Condition.Collision("Bullet",gameObject)){
            Action.Edit("this.health","this.health-Bullet.damage",scopeList);
            Action.PlaySound("HellephantHurt",gameObject);
            Action.PlayParticles("HitParticles",gameObject);
        }
        if(Condition.Compare("this.health<=0",scopeList)){
            Action.Edit("#Score","#Score+50",scopeList);
            Action.Spawn("HellephantDead", gameObject, "0", "0", "0", "0", "0", "0", scopeList);
            Action.Delete(gameObject);
        }
        if(! Condition.Check("this.moving",scopeList)){
            Action.Animate("Idle",gameObject);
        }
        if(Condition.Check("this.moving",scopeList)){
            Action.Animate("Move",gameObject);
        }
    }
    public Dictionary<string, GameObject> scopeList = new Dictionary<string, GameObject>();
    void Start() {
        scopeList = Utils.CreateScope(gameObject.GetInstanceID(),"Edit(this.moving,1);NavigateTo(this.speed,Player.x,Player.y,Player.z);Compare(Player.health<0);Edit(this.moving,0);Edit(this.speed,0);Collision(Bullet);Edit(this.health,this.health-Bullet.damage);PlaySound(HellephantHurt);PlayParticles(HitParticles);Compare(this.health<=0);Edit(#Score,#Score+50);Spawn(HellephantDead,this);Delete(this);Check(this.moving);Animate(Idle);Animate(Move)");
        if (Active) gameObject.SetActive(true);
        else gameObject.SetActive(false);
    }
    public Dictionary<string, HashSet<GameObject>> TagCollisions = new Dictionary<string, HashSet<GameObject>>();
    void OnTriggerEnter(Collider other) {
        GameObject otherActor = other.transform.root.gameObject;
        if (TagCollisions.ContainsKey(otherActor.tag))
            TagCollisions[otherActor.tag].Add(otherActor);
    }
    void OnTriggerExit(Collider other) {
        GameObject otherActor = other.transform.root.gameObject;
        if (TagCollisions.ContainsKey(otherActor.tag))
            TagCollisions[otherActor.tag].Remove(otherActor);
    }
    void Awake() {
        TagCollisions["Untagged"] = new HashSet<GameObject>();
        TagCollisions["Player"] = new HashSet<GameObject>();
        TagCollisions["Enemy"] = new HashSet<GameObject>();
        TagCollisions["Obstacle"] = new HashSet<GameObject>();
        TagCollisions["Bullet"] = new HashSet<GameObject>();
        TagCollisions["ZomBunny"] = new HashSet<GameObject>();
        TagCollisions["ZomBear"] = new HashSet<GameObject>();
        TagCollisions["Hellephant"] = new HashSet<GameObject>();
    }
}
